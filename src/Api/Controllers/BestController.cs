using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Windlet.Api.Auth;
using Windlet.Api.Services;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Contracts.Security;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Api.Controllers;

/// <summary>
/// THE ONE ENTRY POINT: the BEST surface of an account, for commands, queries and workflows.
/// Route base: /api/best/tenants/{tenantId}
/// Commands:  GET /commands, GET /commands/{schema}/{version}, POST /commands
/// Queries:   GET /queries, GET /queries/{schema}/{version}, GET /queries/{schema}
/// Workflows: GET /workflows, GET /workflows/{id}
///
/// Two independent gates in front of every command, both deny-by-default: the host allow-list (which commands this HOST
/// exposes) and the schema's own <c>x-scope</c> against the credential (which commands THIS credential may send: an account's
/// key or session sends tenant commands, a node key sends node commands, the platform sends anything; and <c>x-sender: person</c>
/// keeps a command to the signed-in person, so no agent approves itself, mints a key or registers a node).
/// The admin lane (Windlet.Ui#29) is the platform tenant's route opened by an administrator's credential, their session or their
/// agent's admin key: it sends admin commands and reads admin queries, and nothing an account's credential opens.
/// Adding a query: register it at startup. Adding a command: a schema file in Schemas plus an allow-list entry.
/// </summary>
[Authorize(AuthenticationSchemes = ApiKeyAuthenticationHandler.SchemeName + "," + PlatformApiKeyAuthenticationHandler.SchemeName + "," + AdminKeyAuthenticationHandler.SchemeName + "," + BestTokenAuthenticationHandler.SchemeName + "," + SessionAuthentication.SchemeName)]
[Route("api/best/tenants/{tenantId}")]
[ApiController]
public class BestController(
    IQueryEndpoint queryEndpoint,
    WrongCodes wrongCodes,
    ICloudEventsHandler cloudEventsHandler,
    ISchemaProvider schemaProvider,
    IBestEnvelopeNormalizer envelopeNormalizer,
    AppSettings settings,
    IDataReader dataReader,
    IMarketStore market,
    CommandAnswers answers,
    ILogger<BestController> logger) : ControllerBase
{
    /// <summary>The BEST spec version this host implements: keep aligned with the newest spec/v* tag. The sign-in guidance carried is 0.9.17's, the newest.</summary>
    public const string BestVersion = "0.9.19";

    private string AuthType => User.FindFirst("AuthType")?.Value ?? string.Empty;
    private bool IsPlatformCaller => AuthType == AuthTypes.PlatformApiKey;
    private bool IsNodeCaller => AuthType == AuthTypes.NodeKey;
    private bool IsPerson => AuthType == AuthTypes.Session;
    private bool IsReadOnly => AuthType == AuthTypes.BestToken;
    private bool IsAdminCaller => AdminLane.IsAdmin(User);
    private bool IsAdminPerson => AdminLane.IsAdminPerson(User);
    private string? CallerNode => User.FindFirst("Node")?.Value;
    private string? CallerAdmin => AdminLane.AdminIdOf(User);
    private string? CallerPerson => CommandSenders.AccountOf(User);
    private string RouteTenant => RouteData.Values["tenantId"] as string ?? string.Empty;
    /// <summary>Where this command may be sent, by how the caller stands to the route: its own account, or a workspace they own or are in. A node's and the platform's stand elsewhere.</summary>
    private string? WorkspaceRefusal(SchemaInfo schema) =>
        IsPlatformCaller || IsAdminCaller || IsNodeCaller ? null : WorkspaceGate.Refusal(schema.Name, schema.Workspace, WorkspaceAccess.Standing(User, RouteTenant), CallerPerson, schema.Permission);

    private string QueryLane => IsPlatformCaller ? QueryLanes.Platform : IsAdminCaller ? QueryLanes.Admin : IsNodeCaller ? QueryLanes.Node : QueryLanes.Tenant;
    private string Origin => $"{Request.Scheme}://{Request.Host}";

    // ── Commands ──

    /// <summary>What this caller may send, after both gates: the allow-list, then the credential's scope.</summary>
    private IEnumerable<SchemaInfo> VisibleCommands()
    {
        var schemas = schemaProvider.GetAvailableSchemas().Where(s => !s.IsPublic);
        if (settings.BestToolPolicy.Mode == BestToolPolicyMode.Enforce)
            schemas = schemas.Where(s => settings.BestToolPolicy.IsAllowed(s.Name));
        if (IsPlatformCaller) return schemas;
        if (IsAdminCaller) return schemas.Where(s => s.IsAdminScoped && (IsAdminPerson || !s.IsPersonOnly));
        if (IsNodeCaller) return schemas.Where(s => s.IsNodeScoped);
        return schemas.Where(s => s.IsTenantScoped && (IsPerson || !s.IsPersonOnly) && WorkspaceRefusal(s) is null);
    }

    [HttpGet("")]
    public IActionResult Index(string tenantId) => IsAdminCaller ? AdminIndex(tenantId) : Ok(new
    {
        service = WellKnownController.ServiceId,
        tenantId,
        paths = new
        {
            commands = $"{Origin}/api/best/tenants/{tenantId}/commands",
            queries = $"{Origin}/api/best/tenants/{tenantId}/queries",
            workflows = $"{Origin}/api/best/tenants/{tenantId}/workflows",
            events = $"{Origin}/api/best/tenants/{tenantId}/events/stream"
        },
        start = $"{Origin}/api/best/tenants/{tenantId}/workflows/io.windlet.workflows.run-a-job",
        note = "New here: get-account says who this is, list-workspaces the workspaces the person works in, each an account of its own whose machines are its own, reached on its route with the same key (best-cli: --tenant <workspace id>), get-menu's own_models the cards on the account's own machines, the workflow io.windlet.workflows.onboard-a-machine how to bring one on, io.windlet.workflows.run-a-job how to run on it. Every command is asynchronous: a 201 acknowledges, and the outcome is read through the queries and the events." + WithheldNote()
    });

    /// <summary>The admin lane's entry: the same paths, and what an administrator's credential reads first.</summary>
    private IActionResult AdminIndex(string tenantId) => Ok(new
    {
        service = WellKnownController.ServiceId,
        lane = QueryLanes.Admin,
        tenantId,
        paths = new
        {
            commands = $"{Origin}/api/best/tenants/{tenantId}/commands",
            queries = $"{Origin}/api/best/tenants/{tenantId}/queries",
            workflows = $"{Origin}/api/best/tenants/{tenantId}/workflows"
        },
        note = "The administrators' lane: get-administrators says who holds an admin key (you among them), get-admin-registration reads an agent's pending request by the code it showed. Approving or denying an agent is the administrator's own, signed in on the admin site; an agent may revoke its own admin key. Every command is asynchronous: a 201 acknowledges, and the outcome is read through the queries."
    });

    /// <summary>A workspace's member opens, closes and retires only the nodes they brought on, and sends onboard-node again only for their own still onboarding (Windlet.Ui#223).</summary>
    private async Task<IActionResult?> NodeOwnerEdgeAsync(string? schemaName, CloudEventRequest ce, string tenantId)
    {
        if (IsPlatformCaller || IsAdminCaller || IsNodeCaller || !WorkspaceGate.IsNodeCommand(schemaName) || !WorkspaceGate.ManagesOnlyOwnNodes(WorkspaceAccess.Standing(User, tenantId))) return null;
        var onboard = schemaName!.Equals("onboard-node", StringComparison.OrdinalIgnoreCase);
        var name = CloudEventTenant.AsObject((object?)ce.Data)?[onboard ? "Name" : "Node"] is JsonValue v && v.TryGetValue<string>(out var given) ? given : null;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var (read, node) = await market.TryGetNodeAsync(tenantId, name);
        if (!read) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The nodes could not be read; try again in a moment."));
        if (onboard && node?.Status != NodeStatuses.Onboarding) return null;
        return WorkspaceGate.NodeRefusal(schemaName, CallerPerson, node) is { } said ? StatusCode(StatusCodes.Status403Forbidden, BestError.From("OPERATION_NOT_ALLOWED", said)) : null;
    }

    [HttpGet("commands")]
    public async Task<IActionResult> GetCommandCatalogue(string tenantId)
    {
        var linked = BestWorkflowCatalogue.WorkflowsBy("command", Drivable);
        var commands = VisibleCommands().SelectMany(s => s.Versions.Select(v =>
        {
            var entry = new Dictionary<string, object?>
            {
                ["schema"] = s.Name,
                ["version"] = v,
                ["commandType"] = ServedSchema.CommandType(s.Title, s.Name),
                ["dataschema"] = $"{Origin}/api/best/tenants/{tenantId}/commands/{s.Name}/{v}",
                ["description"] = v == s.Versions[^1] ? s.Description : DescriptionOf(s.Name, v) ?? s.Description
            };
            if (linked.TryGetValue(s.Name, out var workflows)) entry["workflows"] = workflows;
            if (s.Impact is { } impact) entry["impact"] = impact;
            return entry;
        })).ToArray();
        return Ok(new { commands });
    }

    /// <summary>An earlier version's own description: the catalogue lists each version of a command (name-model/1.0 and 2.0, Windlet.Ui#276) by what it takes.</summary>
    private string? DescriptionOf(string schema, string version)
    {
        try { return System.Text.Json.Nodes.JsonNode.Parse(schemaProvider.GetSchema(schema, version))?["description"]?.GetValue<string>(); }
        catch (Exception) { return null; }
    }

    [HttpGet("commands/{schema}/{version}")]
    public async Task<IActionResult> GetCommandSchema(string schema, string version)
    {
        // A command this caller may not send is indistinguishable from a missing one.
        if (!VisibleCommands().Any(s => string.Equals(s.Name, schema, StringComparison.OrdinalIgnoreCase)))
            return NotFound(BestError.From("SCHEMA_NOT_FOUND", NearestCommands.Refusal(schema, VisibleCommands().Select(s => s.Name))));
        try
        {
            var served = ServedSchema.Command(schemaProvider.GetSchema(schema, version), schema, BestWorkflowCatalogue.WorkflowsBy("command", Drivable));
            return Content(served, "application/schema+json");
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
        // Read-only token scope (BEST 0.9.8): an exchanged token is URL-safe precisely because it can never submit a command.
        if (IsReadOnly)
            return StatusCode(StatusCodes.Status403Forbidden, BestError.From("OPERATION_NOT_ALLOWED",
                $"This access token is read-only (queries, catalogues, events). Send commands with the account's key in the {AuthConstants.ApiKeyHeaderName} header, or the person's session."));

        // The PAYLOAD's TenantId must equal the route tenant, so a valid key cannot act on another account by smuggling its id
        // inside the body. Exact comparison: TenantId is a partition key downstream. The platform credential acts for any tenant.
        if (!IsPlatformCaller && !IsAdminCaller)
        {
            var payloadTenant = CloudEventTenant.Extract((object?)ce.Data);
            if (!string.IsNullOrWhiteSpace(payloadTenant) && !string.Equals(payloadTenant, tenantId, StringComparison.Ordinal))
            {
                logger.LogError("BEST command rejected: payload tenant does not match route tenant (type '{Type}')", ce.Type);
                return StatusCode(StatusCodes.Status403Forbidden, BestError.From("FORBIDDEN", "Command tenant does not match the authenticated tenant."));
            }
        }

        // The edge anti-corruption layer: a conformant envelope is rewritten to the internal dialect, the type and source the schema's own.
        var normalized = envelopeNormalizer.Normalize(ce);

        if (CheckGates(ce, normalized.SchemaName) is { } refused) return refused;
        // The platform names who a flow it carries is for (Windlet.Ui#48); a name it cannot read is refused, never recorded as the platform.
        var named = Request.Headers.TryGetValue(CommandSender.OnBehalfOfHeader, out var onBehalfOfValues);
        var onBehalfOf = onBehalfOfValues.Count == 1 ? onBehalfOfValues[0] : null;
        if (IsPlatformCaller && named && CommandSender.Parse(onBehalfOf) is null)
            return BadRequest(BestError.From("INVALID_PARAMETER", $"{CommandSender.OnBehalfOfHeader} must be kind:id, the kind one of person, agent, node, admin or system and the id 1 to {CommandSender.IdMaxLength} characters; leave it out for a command of the platform's own."));
        if (NodeEdge(normalized.SchemaName, ce) is { } notThisNode) return notThisNode;
        if (AdminEdge(normalized.SchemaName, ce) is { } notThisAdmin) return notThisAdmin;
        if (await AgentKeyEdgeAsync(normalized.SchemaName, ce, tenantId) is { } notItsKey) return notItsKey;
        if (await NewKeyEdgeAsync(normalized.SchemaName, tenantId) is { } signInAgain) return signInAgain;
        if (await RegistrationDecisionEdgeAsync(normalized.SchemaName, ce, tenantId) is { } wrongCode) return wrongCode;
        if (await AdminDecisionEdgeAsync(normalized.SchemaName, ce) is { } wrongAdminCode) return wrongAdminCode;
        if (await WorkspaceEdge.EnrichAsync(normalized.SchemaName, ce, tenantId, IsPlatformCaller ? null : CallerPerson, dataReader, market, DateTime.UtcNow) is { } refusal)
            return refusal.Unavailable
                ? StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", refusal.Message))
                : BadRequest(BestError.From("INVALID_PARAMETER", refusal.Message));
        if (await NodeOwnerEdgeAsync(normalized.SchemaName, ce, tenantId) is { } notTheirNode) return notTheirNode;
        // A closed account puts no machine on the market from its own route; it can still take one off, and the administrators' lane goes whatever the account's state (PlatformRouter).
        if (!IsAdminCaller && !IsPlatformCaller && normalized.SchemaName?.ToLowerInvariant() is "onboard-node" or "open-node")
        {
            var (accountRead, account) = await dataReader.TryGetAccountAsync(tenantId);
            if (!accountRead) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The account could not be read; try again in a moment."));
            if (account?.ClosedAt is not null) return BadRequest(BestError.From("INVALID_PARAMETER", "This account is closed: it takes no order and puts no node on the market. close-node and retire-node still take its machines off."));
        }
        // The account a tenant command acts on is the route's: written here, so a payload that leaves it out is still partitioned.
        // Whatever shape the payload came in (a JsonElement from a plain JSON body, a JsonObject once an edge above rewrote it), so a
        // command that names no account never falls to a component's own default, such as onboard-node's platform fleet. The platform
        // credential gets the same for an account's own command (x-scope tenant) on an account's route, since none of those schemas
        // requires TenantId (Windlet.Ui#182); a tenant-or-admin command it leaves TenantId out of stays the fleet's, as on the administrators' lane.
        var writesRoute = !IsPlatformCaller && !IsAdminCaller
            || IsPlatformCaller && !string.Equals(tenantId, settings.PlatformTenantId, StringComparison.Ordinal) && string.Equals(SchemaScope(normalized.SchemaName), CommandScopes.Tenant, StringComparison.OrdinalIgnoreCase);
        if (writesRoute && CloudEventTenant.AsObject((object?)ce.Data) is { } payload
            && (!payload.ContainsKey("TenantId") || payload["TenantId"] is JsonValue givenTenant && givenTenant.TryGetValue<string>(out var givenText) && string.IsNullOrWhiteSpace(givenText)))
        {
            payload["TenantId"] = tenantId;
            ce.Data = payload;
        }

        // Exceptions from Process (validation, a refusal by the platform) are mapped to the BEST error envelope by BestExceptionFilter.
        var sender = CommandSenders.From(User, onBehalfOf);
        var result = await cloudEventsHandler.Process(ce, sender: sender);

        // BEST 0.9.2: the 201 echoes the effective correlation identifier, the value events carry and ?correlationId= filters by.
        var correlationId = CloudEventTenant.ExtractString((object?)ce.Data, "CorrelationId", "correlationId") ?? result;
        var body = new JsonObject { ["id"] = correlationId, ["correlationId"] = correlationId };
        // What the command answers once (a key minted here): taken into this 201 and gone.
        if (answers.TakePlain(ce.Id) is { } plain) body["answer"] = plain;
        else if (answers.Take(ce.Id) is { } answer) body["answer"] = NodeOnboarding.IsPending(answer) ? NodeOnboarding.Answer(answer, Origin, NodeOnboarding.DoorRegistry(settings.Registry.Host)) : Completed(answer, tenantId);
        return StatusCode(StatusCodes.Status201Created, body);
    }

    /// <summary>A one-time answer, completed with where the credential it carries is used.</summary>
    private JsonObject Completed(JsonObject answer, string tenantId)
    {
        var endpoint = $"{Origin}/api/best/tenants/{tenantId}";
        answer["auth_header"] = AuthConstants.ApiKeyHeaderName;
        answer["endpoint"] = endpoint;
        answer["manifest"] = $"{Origin}/.well-known/best/{tenantId}";
        answer["events"] = $"{endpoint}/events/stream";
        answer["http"] = new JsonObject
        {
            ["header"] = $"{AuthConstants.ApiKeyHeaderName}: <access_token>",
            ["commands"] = $"{endpoint}/commands",
            ["queries"] = $"{endpoint}/queries",
            ["events"] = $"{endpoint}/events"
        };
        return answer;
    }

    /// <summary>Both command gates: the host allow-list and the per-credential scope. Null when the command may proceed.</summary>
    private string? SchemaScope(string? schemaName) =>
        schemaProvider.GetAvailableSchemas().FirstOrDefault(s => string.Equals(s.Name, schemaName, StringComparison.OrdinalIgnoreCase))?.Scope;

    private IActionResult? CheckGates(CloudEventRequest ce, string? schemaName)
    {
        if (schemaName is null)
            return StatusCode(StatusCodes.Status403Forbidden, BestError.From("OPERATION_NOT_ALLOWED", "Command has no dataschema; a dataschema from the command catalogue is required."));

        var info = schemaProvider.GetAvailableSchemas().FirstOrDefault(s => string.Equals(s.Name, schemaName, StringComparison.OrdinalIgnoreCase));
        if (info is { IsPublic: true })
        {
            logger.LogError("BEST command rejected — public-scope command '{Schema}' sent on an account's route", schemaName);
            return StatusCode(StatusCodes.Status403Forbidden, BestError.From("OPERATION_NOT_ALLOWED", $"Command '{schemaName}' belongs to no account's surface."));
        }

        // Gate 2, the credential's scope. NOT subject to LogOnly: the mode exists to roll out list changes without breaking callers,
        // whereas letting a key send another scope's command is the thing this gate prevents. An unknown schema is platform-only
        // by the same fail-closed rule the catalogue uses, and answers as a missing one: a caller cannot tell them apart. A 400,
        // as the spec's "unknown type is rejected by validation": the route exists, the command does not.
        if (!IsPlatformCaller)
        {
            var sendable = info is not null && (IsAdminCaller ? info.IsAdminScoped : IsNodeCaller ? info.IsNodeScoped : info.IsTenantScoped);
            if (!sendable)
            {
                logger.LogInformation("BEST command refused — '{Schema}' is not one this credential may send", schemaName);
                return BadRequest(BestError.From("UNKNOWN_COMMAND", NearestCommands.Refusal(schemaName, VisibleCommands().Select(s => s.Name))));
            }
            if (info!.IsPersonOnly && IsAdminCaller && !IsAdminPerson)
            {
                logger.LogError("BEST command rejected — '{Schema}' is the administrator's own, sent with an admin key", schemaName);
                return StatusCode(StatusCodes.Status403Forbidden, BestError.From("OPERATION_NOT_ALLOWED",
                    $"Command '{schemaName}' is sent by the administrator themselves, signed in on the admin site: an agent does not approve or deny an agent. Ask the administrator to do it there."));
            }
            if (info.IsPersonOnly && !IsAdminCaller && !IsPerson)
            {
                logger.LogError("BEST command rejected — '{Schema}' is the person's own, sent with a key", schemaName);
                return StatusCode(StatusCodes.Status403Forbidden, BestError.From("OPERATION_NOT_ALLOWED",
                    $"Command '{schemaName}' is sent by the person themselves, signed in on the site: an agent does not approve an agent, mint a key, register a node or disconnect a directory. Ask the person to do it there."));
            }
            if (WorkspaceRefusal(info) is { } elsewhere)
            {
                logger.LogInformation("BEST command refused — '{Schema}' is not sent from where this caller stands", schemaName);
                return StatusCode(StatusCodes.Status403Forbidden, BestError.From("OPERATION_NOT_ALLOWED", elsewhere));
            }
        }

        // Gate 1, the host allow-list.
        if (settings.BestToolPolicy.IsAllowed(schemaName)) return null;
        if (settings.BestToolPolicy.Mode == BestToolPolicyMode.LogOnly)
        {
            logger.LogInformation("BEST LogOnly: command '{Type}' would be rejected (OPERATION_NOT_ALLOWED)", ce.Type);
            return null;
        }
        logger.LogError("BEST command rejected by tool policy: '{Schema}'", schemaName);
        return StatusCode(StatusCodes.Status403Forbidden, BestError.From("OPERATION_NOT_ALLOWED", $"Command '{schemaName}' is not allowed on this host."));
    }

    /// <summary>A node speaks for itself: the Node a node command names is the key's own, written from the credential, never taken from the payload.</summary>
    private IActionResult? NodeEdge(string? schemaName, CloudEventRequest ce)
    {
        if (!IsNodeCaller || schemaName is null) return null;
        if (CloudEventTenant.AsObject((object?)ce.Data) is not { } data) return null;
        var named = CloudEventTenant.ExtractString(data, "Node");
        if (named is not null && !string.Equals(named, CallerNode, StringComparison.Ordinal))
            return StatusCode(StatusCodes.Status403Forbidden, BestError.From("FORBIDDEN", "Node does not match the node this key belongs to."));
        data["Node"] = CallerNode;
        ce.Data = data;
        return null;
    }

    private static readonly HashSet<string> NewKeys = new(["approve-registration", "generate-api-key"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A key opens every workspace its person is in, so a new one is given only to a person who could enter there now (Windlet.Ui#41): when a
    /// directory opens one of their workspaces, they are signed in with it. Otherwise someone a company turned off, still a member and still
    /// holding a sign-in of their own, would give themselves another way in. One of several directories is enough: a session is of one.
    /// </summary>
    private async Task<IActionResult?> NewKeyEdgeAsync(string? schemaName, string tenantId)
    {
        if (schemaName is null || !NewKeys.Contains(schemaName) || !IsPerson || IsAdminCaller) return null;
        var (read, theirs) = await dataReader.TryGetMembershipsAsync(tenantId);
        var accounts = await Task.WhenAll(theirs.Select(m => dataReader.TryGetAccountAsync(m.WorkspaceId)));
        if (!read || accounts.Any(a => !a.Success)) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "Your workspaces could not be read; try again in a moment."));
        var connected = accounts.Select(a => a.Account).Where(a => a?.Directory is not null).ToList();
        if (connected.Count == 0 || connected.Any(a => DirectorySession.Missing(a, User) is null)) return null;
        var said = DirectoryNames.Said(connected[0]!.Directory!.Provider);
        return StatusCode(StatusCodes.Status403Forbidden, BestError.From("FORBIDDEN",
            $"A new agent key would open a workspace you enter with your company's {said} account. Open that workspace, sign in with {said} there, then do this again. With no {said} account at that company, ask the workspace's owner to remove you from it."));
    }

    private static readonly HashSet<string> RegistrationDecisions = new(["approve-registration", "deny-registration"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A decision on a registration names the pending registration its code resolves to: a wrong code counts against the
    /// person as a wrong lookup does, and five in fifteen minutes refuse both until the window moves on.
    /// </summary>
    private async Task<IActionResult?> RegistrationDecisionEdgeAsync(string? schemaName, CloudEventRequest ce, string tenantId)
    {
        if (schemaName is null || !RegistrationDecisions.Contains(schemaName) || IsPlatformCaller) return null;
        if (TooManyWrongCodes(tenantId) is { } limited) return limited;
        var code = CloudEventTenant.ExtractString((object?)ce.Data, "UserCode");
        if (code is null || !UserCode.IsValid(code)) return WrongCode(tenantId);
        var (read, pending) = await dataReader.TryGetPendingRegistrationByUserCodeAsync(UserCode.Normalize(code));
        if (!read) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The registrations could not be read; try again."));
        if (pending is null || pending.EffectiveStatus(DateTime.UtcNow) != RegistrationStatus.Pending
            || !string.Equals(pending.Id, CloudEventTenant.ExtractString((object?)ce.Data, "CorrelationId"), StringComparison.OrdinalIgnoreCase))
            return WrongCode(tenantId);
        return null;
    }

    /// <summary>An agent ends its own key and no other: KeyId is the one it presented, written here, whatever else it names.</summary>
    private async Task<IActionResult?> AgentKeyEdgeAsync(string? schemaName, CloudEventRequest ce, string tenantId)
    {
        if (schemaName != "revoke-api-key" || AuthType != AuthTypes.ApiKey || CloudEventTenant.AsObject((object?)ce.Data) is not { } data) return null;
        var (read, account) = await dataReader.TryGetAccountAsync(tenantId);
        if (!read) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The account could not be read; try again in a moment."));
        if (account?.IsWorkspace == true) return null; // Holds no key: the workspace's own edge says which route the command belongs on.
        var own = account?.AgentKeyOf(AuthConstants.Sha256Hex(Request.Headers[AuthConstants.ApiKeyHeaderName].ToString()))?.Id;
        var named = CloudEventTenant.ExtractString(data, "KeyId");
        if (own is null || (named is not null && named != own))
            return StatusCode(StatusCodes.Status403Forbidden, BestError.From("FORBIDDEN", "KeyId: an agent may end only the key it holds on this account, by leaving KeyId out. The person revokes any other on the account page."));
        data["KeyId"] = own;
        ce.Data = data;
        return null;
    }

    /// <summary>
    /// An administrator speaks for themselves: the AdminId (and AdminEmail) an admin command names are the credential's own,
    /// written here, never taken from the payload; revoke-admin-key ends the caller's own key, its CorrelationId the caller.
    /// </summary>
    private IActionResult? AdminEdge(string? schemaName, CloudEventRequest ce)
    {
        if (!IsAdminCaller || schemaName is null) return null;
        if (string.Equals(schemaName, "onboard-node", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(CloudEventTenant.Extract((object?)ce.Data)))
            return BadRequest(BestError.From("INVALID_PARAMETER", "TenantId: the administrators' lane onboards a node of the platform's fleet, so leave it out. A node of an account is onboarded on that account's route, by its owner or, on a workspace, by anyone in it, or their agent."));
        // The market's admin commands and a platform setting name no administrator: the sender, stamped as for every command, says who.
        if (MarketCommands.AdminNodeCommands.Contains(schemaName) || string.Equals(schemaName, "set-platform-setting", StringComparison.OrdinalIgnoreCase) || string.Equals(schemaName, "set-account-setting", StringComparison.OrdinalIgnoreCase) || string.Equals(schemaName, "disconnect-workspace-directory", StringComparison.OrdinalIgnoreCase) || string.Equals(schemaName, "grant-cash", StringComparison.OrdinalIgnoreCase) || string.Equals(schemaName, "refund-cash", StringComparison.OrdinalIgnoreCase) || string.Equals(schemaName, "submit-support-reply", StringComparison.OrdinalIgnoreCase)) return null;
        // forget-apikey names the administrator whose key ends, any of them: the payload's User, never the caller.
        if (string.Equals(schemaName, "forget-apikey", StringComparison.OrdinalIgnoreCase)) return null;
        if (CloudEventTenant.AsObject((object?)ce.Data) is not { } data) return null;
        var named = CloudEventTenant.ExtractString(data, "AdminId");
        if (named is not null && !string.Equals(named, CallerAdmin, StringComparison.Ordinal))
            return StatusCode(StatusCodes.Status403Forbidden, BestError.From("FORBIDDEN", "AdminId does not match the administrator this credential belongs to: leave it out, it is set from the credential."));
        data["AdminId"] = CallerAdmin;
        if (string.Equals(schemaName, "approve-admin-registration", StringComparison.OrdinalIgnoreCase))
            data["AdminEmail"] = User.FindFirst("AdminEmail")?.Value;
        if (string.Equals(schemaName, "revoke-admin-key", StringComparison.OrdinalIgnoreCase))
            data["CorrelationId"] = CallerAdmin;
        ce.Data = data;
        return null;
    }

    private static readonly HashSet<string> AdminDecisions = new(["approve-admin-registration", "deny-admin-registration"], StringComparer.OrdinalIgnoreCase);

    /// <summary>An administrator's decision names the pending admin registration its code resolves to, under the same wrong-code limit as a person's, counted per administrator.</summary>
    private async Task<IActionResult?> AdminDecisionEdgeAsync(string? schemaName, CloudEventRequest ce)
    {
        if (schemaName is null || !AdminDecisions.Contains(schemaName) || !IsAdminCaller) return null;
        var counted = $"admin:{CallerAdmin}";
        if (TooManyWrongCodes(counted) is { } limited) return limited;
        var code = CloudEventTenant.ExtractString((object?)ce.Data, "UserCode");
        if (code is null || !UserCode.IsValid(code)) return WrongCode(counted);
        var (read, pending) = await dataReader.TryGetPendingAdminRegistrationByUserCodeAsync(UserCode.Normalize(code));
        if (!read) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The admin registrations could not be read; try again."));
        if (pending is null || pending.EffectiveStatus(DateTime.UtcNow) != RegistrationStatus.Pending
            || !string.Equals(pending.Id, CloudEventTenant.ExtractString((object?)ce.Data, "CorrelationId"), StringComparison.OrdinalIgnoreCase))
            return WrongCode(counted);
        return null;
    }

    private IActionResult? TooManyWrongCodes(string person)
    {
        if (wrongCodes.Wait(person) is not { } wait) return null;
        logger.LogWarning("Activation refused: {Limit} wrong codes in {Minutes} minutes", WrongCodes.Limit, wrongCodes.Window.TotalMinutes);
        Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString();
        return StatusCode(StatusCodes.Status429TooManyRequests, BestError.From("RATE_LIMITED",
            $"Too many wrong codes: {WrongCodes.Limit} in {wrongCodes.Window.TotalMinutes:0} minutes. Wait up to {wrongCodes.Window.TotalMinutes:0} minutes, then try again."));
    }

    private IActionResult WrongCode(string person)
    {
        var misses = wrongCodes.Miss(person);
        logger.LogWarning("Wrong activation code: {Misses} of {Limit} in {Minutes} minutes", misses, WrongCodes.Limit, wrongCodes.Window.TotalMinutes);
        return NotFound(BestError.From("NOT_FOUND", "No pending registration for that code. It may have expired - ask the agent to start again - or the code is not the one it showed you."));
    }

    // ── Workflows ──

    /// <summary>A recipe is published to the caller that can drive it: the host's allow-list, the commands this credential may send and the queries this host answers on its lane.</summary>
    private Func<string, string, bool> Drivable
    {
        get
        {
            var visible = VisibleCommands().Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var lane = QueryLane;
            var stacks = HttpContext?.RequestServices.GetService<StackCatalogue>();
            return (kind, schema) => kind == "command" ? visible.Contains(schema) : queryEndpoint.GetSchema(schema, "1.0", lane) is not null && (stacks?.Leads(schema) ?? true);
        }
    }

    /// <summary>
    /// The recipes this caller cannot drive here only for where it stands or its role (Windlet.Ui#208), each with the words a command of it is
    /// refused with: a member of a workspace learns a recipe exists and who drives it, rather than finding nothing. Told on the route's
    /// entry and by the recipe's id, never in the workflow index, whose shape is BEST's.
    /// </summary>
    private IReadOnlyList<(string Id, string Name, string Why)> Withheld()
    {
        if (IsPlatformCaller || IsAdminCaller || IsNodeCaller) return [];
        var schemas = schemaProvider.GetAvailableSchemas().Where(s => !s.IsPublic);
        if (settings.BestToolPolicy.Mode == BestToolPolicyMode.Enforce)
            schemas = schemas.Where(s => settings.BestToolPolicy.IsAllowed(s.Name));
        // One read of the schemas for both what is refused and what is visible, as VisibleCommands reads it.
        var refused = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in schemas.Where(s => s.IsTenantScoped && (IsPerson || !s.IsPersonOnly)))
            if (WorkspaceRefusal(s) is { } why) refused[s.Name] = why;
            else visible.Add(s.Name);
        if (refused.Count == 0) return [];
        var lane = QueryLane;
        return BestWorkflowCatalogue.Withheld((kind, schema) => kind == "command" ? visible.Contains(schema) : queryEndpoint.GetSchema(schema, "1.0", lane) is not null, refused);
    }

    /// <summary>What the route's entry says of them: BEST's workflow index holds only what the caller drives, so they are told here, in words.</summary>
    private string WithheldNote() =>
        Withheld() is { Count: > 0 } withheld
            ? " Workflows that exist and are not yours to drive on this route, each with why (asked for by its id, it answers 403 with the same words): "
              + string.Join("; ", withheld.Select(w => $"{w.Id}: {w.Why}"))
            : string.Empty;

    [HttpGet("workflows")]
    public IActionResult GetWorkflows(string tenantId) => Ok(new { workflows = BestWorkflowCatalogue.BuildIndex(Drivable) });

    [HttpGet("workflows/{id}")]
    public IActionResult GetWorkflow(string tenantId, string id)
    {
        var baseUrl = $"{Origin}/api/best/tenants/{tenantId}";
        var recipe = BestWorkflowCatalogue.BuildRecipe(id, baseUrl, Drivable);
        if (recipe is not null) return Ok(recipe);
        foreach (var held in Withheld().Where(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase)))
            return StatusCode(StatusCodes.Status403Forbidden, BestError.From("OPERATION_NOT_ALLOWED",
                $"The workflow '{held.Id}' ({held.Name}) is not yours to drive on this route. {held.Why} GET /workflows lists what you can drive here."));
        var name = id.Split('.').Last();
        var query = queryEndpoint.GetCatalogue(tenantId, $"{baseUrl}/queries", QueryLane).FirstOrDefault(q => string.Equals(q.Schema, name, StringComparison.OrdinalIgnoreCase));
        return NotFound(BestError.From("WORKFLOW_NOT_FOUND", query is not null
            ? $"No workflow '{id}': {query.Schema} is a QUERY. Read it with GET {baseUrl}/queries/{query.Schema} (its parameters at {query.DataSchema})."
            : $"No workflow '{id}'. GET /workflows lists the published ids."));
    }

    // ── Queries ──

    [HttpGet("queries")]
    public IActionResult GetQueryCatalogue(string tenantId)
    {
        var baseUrl = $"{Origin}/api/best/tenants/{tenantId}/queries";
        var linked = BestWorkflowCatalogue.WorkflowsBy("query", Drivable);
        var queries = queryEndpoint.GetCatalogue(tenantId, baseUrl, QueryLane)
            .Select(e => linked.TryGetValue(e.Schema, out var workflows)
                ? new { schema = e.Schema, version = e.Version, description = e.Description, dataschema = e.DataSchema, workflows }
                : (object)e)
            .ToArray();
        return Ok(new { queries });
    }

    [HttpGet("queries/{schema}/{version}")]
    public IActionResult GetQuerySchema(string tenantId, string schema, string version)
    {
        var json = queryEndpoint.GetSchema(schema, version, QueryLane);
        if (json is null) return NotFound(BestError.From("SCHEMA_NOT_FOUND", $"No query schema found for '{schema}/{version}'"));
        return Content(ServedSchema.Query(json, schema, BestWorkflowCatalogue.WorkflowsBy("query", Drivable)), "application/schema+json");
    }

    [HttpGet("queries/{schema}")]
    public async Task<IActionResult> ExecuteQuery(string tenantId, string schema)
    {
        var parameters = Request.Query.ToDictionary(kv => kv.Key, kv => (string?)kv.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        // The authenticated tenant travels as the ExecuteAsync argument, never as a caller-supplied parameter.
        parameters.Remove("tenantId");
        parameters.Remove("tenant");
        // The credential a header-constrained client carries in the query string (RFC 6750 §2.3) is the door's, never the query's.
        parameters.Remove("access_token");
        parameters.Remove(QueryEndpoint.CallerParameter);
        parameters.Remove(QueryEndpoint.NodeParameter);
        parameters.Remove(QueryEndpoint.AdminParameter);
        parameters.Remove(QueryEndpoint.OrderTokenParameter);
        if (Request.Headers.TryGetValue(QueryEndpoint.OrderTokenHeader, out var orderToken))
            parameters[QueryEndpoint.OrderTokenParameter] = orderToken.ToString();
        if (CommandSenders.AccountOf(User) is { } caller) parameters[QueryEndpoint.CallerParameter] = caller;
        if (CallerNode is { } node) parameters[QueryEndpoint.NodeParameter] = node;
        if (CallerAdmin is { } admin) parameters[QueryEndpoint.AdminParameter] = admin;

        var result = await queryEndpoint.ExecuteAsync(tenantId, schema, parameters, QueryLane);
        if (result.NoStore) Response.Headers.CacheControl = "no-store";
        if (result.IsError)
        {
            if (result.RetryAfterSeconds is { } retry) Response.Headers.RetryAfter = retry.ToString();
            return StatusCode(result.Status, BestError.From(result.ErrorCode!, result.ErrorMessage!));
        }
        return Ok(result.Data);
    }
}
