using Api.Baas.Services;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.ComponentModel.DataAnnotations;

namespace Api.Baas.Controllers;

/// <summary>
/// The anonymous PUBLIC tenant — the way in for an agent that knows only the manifest.
/// Route base: /api/best/tenants/public. Same three standard capabilities every tenant declares
/// (commands, queries, workflows), no credential, the strictest rate limits on the host, and a
/// catalogue that contains ONLY `x-scope: public` operations: request-registration, the two
/// registration queries and the register-an-agent workflow. Nothing tenant-partitioned is ever
/// served here. The literal `public` segment outranks BestController's {tenantId} in routing.
/// </summary>
[AllowAnonymous]
[Route("api/best/tenants/" + PublicTenant.Id)]
[ApiController]
public class PublicOnboardingController(
    PublicQueryEndpoint queryEndpoint,
    ICloudEventsHandler cloudEventsHandler,
    ISchemaProvider schemaProvider,
    IBestEnvelopeNormalizer envelopeNormalizer,
    AppSettings settings,
    ILogger<PublicOnboardingController> logger) : ControllerBase
{
    private string Origin => $"{Request.Scheme}://{Request.Host}";
    private string BaseUrl => $"{Origin}/api/best/tenants/{PublicTenant.Id}";

    private IEnumerable<SchemaInfo> VisibleCommands()
    {
        var schemas = schemaProvider.GetAvailableSchemas().Where(s => s.IsPublic);
        if (settings.BestToolPolicy.Mode == BestToolPolicyMode.Enforce)
            schemas = schemas.Where(s => settings.BestToolPolicy.IsAllowed(s.Name));
        return schemas;
    }

    // ── Commands ──────────────────────────────────────────────────────────────

    /// <summary>
    /// THE ENDPOINT THE MANIFEST ADVERTISES, ANSWERING FOR ITSELF (2026-09-11). The manifest names this URL as the
    /// onboarding service's endpoint, and an agent sent here by it used to get a bare 404 — a dead end at the exact
    /// moment someone said "sign me up for Synion". One page: what this surface is for, the one thing to read, and
    /// every path on it.
    /// </summary>
    [HttpGet("")]
    [EnableRateLimiting("public-read")]
    public IActionResult Index() => Ok(new
    {
        service = "io.synion.onboarding",
        what = "Register yourself as a person's agent, and get the API key of their account WITHOUT a browser of your own. Signing in and signing up are the PERSON's, on the website: you never do either and never ask for a password. You register; they open the link you show them, sign in (or sign up - the page offers both) and approve you once with a short code. That approval is the point of this surface.",
        // ONE recipe (2026-09-20): what the agent does is the same whether the person has an account or not.
        register = $"{BaseUrl}/workflows/io.synion.workflows.register-an-agent",
        start = $"{BaseUrl}/workflows",
        paths = new
        {
            workflows = $"{BaseUrl}/workflows",
            commands = $"{BaseUrl}/commands",
            queries = $"{BaseUrl}/queries",
            token = $"{Origin}/api/best/auth/token"
        },
        manifest = $"{Origin}/.well-known/best",
        documentation = $"{Origin}/docs",
        note = "Everything else the studio can do lives on a TENANT's own surface and needs that tenant's API key in the X-Api-Key header. Follow register to get one."
    });

    [HttpGet("commands")]
    [EnableRateLimiting("public-read")]
    public IActionResult GetCommandCatalogue()
    {
        var commands = VisibleCommands().SelectMany(s => s.Versions.Select(v =>
        {
            var entry = new Dictionary<string, object?>
            {
                ["schema"] = s.Name,
                ["version"] = v,
                // BEST 0.9.11: the exact envelope type, so no consumer has to guess it from the schema name.
                ["commandType"] = ServedSchema.CommandType(s.Title, s.Name),
                ["dataschema"] = $"{BaseUrl}/commands/{s.Name}/{v}",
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
    [EnableRateLimiting("public-read")]
    public IActionResult GetCommandSchema(string schema, string version)
    {
        if (!VisibleCommands().Any(s => string.Equals(s.Name, schema, StringComparison.OrdinalIgnoreCase)))
            return NotFound(BestError.From("SCHEMA_NOT_FOUND", $"Schema '{schema}/{version}' not found."));
        try
        {
            return Content(ServedSchema.Command(schemaProvider.GetSchema(schema, version), schema, BestWorkflowCatalogue.WorkflowsByCommand),
                "application/schema+json");
        }
        catch (FileNotFoundException)
        {
            return NotFound(BestError.From("SCHEMA_NOT_FOUND", $"Schema '{schema}/{version}' not found."));
        }
    }

    [HttpPost("commands")]
    [EnableRateLimiting("public-write")]
    public async Task<IActionResult> SendCommand([FromBody][Required] CloudEventRequest ce)
    {
        var normalized = envelopeNormalizer.Normalize(ce);
        var schemaName = normalized.SchemaName;

        // Only public-scope, allow-listed commands exist here. Anything else — a tenant or platform
        // command, an unknown schema — is refused before it can touch a queue.
        var info = schemaName is null
            ? null
            : schemaProvider.GetAvailableSchemas().FirstOrDefault(s => string.Equals(s.Name, schemaName, StringComparison.OrdinalIgnoreCase));
        if (info is null || !info.IsPublic || !settings.BestToolPolicy.IsAllowed(info.Name))
        {
            logger.LogError("Public surface rejected command '{Type}' (dataschema '{DataSchema}')", ce.Type, ce.DataSchema?.ToString() ?? "<none>");
            return StatusCode(StatusCodes.Status403Forbidden,
                BestError.From("OPERATION_NOT_ALLOWED",
                    schemaName is null
                        ? "Command has no dataschema; a dataschema from this surface's command catalogue is required"
                        : $"Command '{schemaName}' is not available on the public surface. Tenant operations need an API key on the tenant's own endpoint."));
        }

        var result = await cloudEventsHandler.Process(ce);
        var correlationId = Contracts.Security.CloudEventTenant.ExtractString((object?)ce.Data, "CorrelationId", "correlationId") ?? result;
        return StatusCode(StatusCodes.Status201Created, new { id = result, correlationId });
    }

    // ── Workflows ─────────────────────────────────────────────────────────────

    [HttpGet("workflows")]
    [EnableRateLimiting("public-read")]
    public IActionResult GetWorkflows() =>
        Ok(new { workflows = BestWorkflowCatalogue.BuildIndex(WorkflowSurface.Public, settings.BestToolPolicy.Mode == BestToolPolicyMode.Enforce ? settings.BestToolPolicy.IsAllowed : null) });

    [HttpGet("workflows/{id}")]
    [EnableRateLimiting("public-read")]
    public IActionResult GetWorkflow(string id)
    {
        var recipe = BestWorkflowCatalogue.BuildRecipe(id, BaseUrl, WorkflowSurface.Public, settings.BestToolPolicy.Mode == BestToolPolicyMode.Enforce ? settings.BestToolPolicy.IsAllowed : null);
        return recipe is null
            ? NotFound(BestError.From("WORKFLOW_NOT_FOUND", $"No workflow '{id}' on the public surface. GET /workflows lists the published ids."))
            : Ok(recipe);
    }

    // ── Queries ───────────────────────────────────────────────────────────────

    [HttpGet("queries")]
    [EnableRateLimiting("public-read")]
    public IActionResult GetQueryCatalogue()
    {
        var queries = queryEndpoint.GetCatalogue(PublicTenant.Id, $"{BaseUrl}/queries")
            .Select(e => BestWorkflowCatalogue.WorkflowsByQuery.TryGetValue(e.Schema, out var workflows)
                ? new { schema = e.Schema, version = e.Version, description = e.Description, dataschema = e.DataSchema, workflows }
                : (object)e)
            .ToArray();
        return Ok(new { queries });
    }

    [HttpGet("queries/{schema}/{version}")]
    [EnableRateLimiting("public-read")]
    public IActionResult GetQuerySchema(string schema, string version)
    {
        var json = queryEndpoint.GetSchema(schema, version);
        if (json is null)
            return NotFound(BestError.From("SCHEMA_NOT_FOUND", $"No query schema found for '{schema}/{version}'"));
        return Content(ServedSchema.Query(json, schema, BestWorkflowCatalogue.WorkflowsByQuery), "application/schema+json");
    }

    [HttpGet("queries/{schema}")]
    [EnableRateLimiting("public-read")]
    public async Task<IActionResult> ExecuteQuery(string schema)
    {
        var parameters = Request.Query.ToDictionary(kv => kv.Key, kv => (string?)kv.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        parameters.Remove("tenantId");
        parameters.Remove("tenant");

        var result = await queryEndpoint.ExecuteAsync(PublicTenant.Id, schema, parameters);
        if (result.IsNotFound) return NotFound(BestError.From(result.ErrorCode!, result.ErrorMessage!));
        if (result.IsError) return BadRequest(BestError.From(result.ErrorCode!, result.ErrorMessage!));
        // A registration answers only to the holder of its id — keep the answer out of shared caches.
        Response.Headers.CacheControl = "no-store";
        return Ok(result.Data);
    }
}

/// <summary>The public tenant's query catalogue — registered separately so nothing tenant-scoped can leak onto it.</summary>
public class PublicQueryEndpoint : global::Services.QueryEndpoint { }
