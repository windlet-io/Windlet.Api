using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Windlet.Api.Services;
using Windlet.Contracts;
using Windlet.Services;

namespace Windlet.Api.Controllers;

/// <summary>
/// THE PUBLIC SURFACE. Route base: /api/best/public, the service the root manifest declares with
/// <c>"authentication": { "type": "none" }</c>. It answers without a credential what a person should hear before they approve an
/// agent: queries alone, since the menu is an account's own (Windlet.Ui#234). An agent obtains its credential at the device authorization
/// endpoint, which is not a BEST operation, and nothing of an account is ever served here.
/// </summary>
[AllowAnonymous]
[Route(PublicPath)]
[ApiController]
[EnableRateLimiting("public-read")]
public class PublicSurfaceController(IQueryEndpoint queryEndpoint) : ControllerBase
{
    public const string PublicPath = "api/best/public";

    private string BaseUrl => $"{Request.Scheme}://{Request.Host}/{PublicPath}";

    [HttpGet("")]
    public IActionResult Index() => Ok(new
    {
        service = WellKnownController.PublicServiceId,
        paths = new { queries = $"{BaseUrl}/queries" },
        note = "The onboarding facts, with no credential. Everything of an account, its menu included, is on that account's own surface, with its key or the person's session."
    });

    [HttpGet("queries")]
    public IActionResult GetQueryCatalogue() => Ok(new
    {
        queries = queryEndpoint.GetCatalogue(string.Empty, $"{BaseUrl}/queries", QueryLanes.Public).ToArray()
    });

    [HttpGet("queries/{schema}/{version}")]
    public IActionResult GetQuerySchema(string schema, string version)
    {
        var json = queryEndpoint.GetSchema(schema, version, QueryLanes.Public);
        return json is null
            ? NotFound(BestError.From("SCHEMA_NOT_FOUND", $"No query schema found for '{schema}/{version}' on the public surface."))
            // No credential sends a command here, so no recipe is published to link: the public surface has no workflows.
            : Content(ServedSchema.Query(json, schema, BestWorkflowCatalogue.WorkflowsBy("query", (_, _) => false)), "application/schema+json");
    }

    [HttpGet("queries/{schema}")]
    public async Task<IActionResult> ExecuteQuery(string schema)
    {
        var parameters = Request.Query.ToDictionary(kv => kv.Key, kv => (string?)kv.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        // A header-constrained client carries its token on every request (RFC 6750 §2.3): the door's, never the query's, here as on an account's surface.
        parameters.Remove("access_token");
        var result = await queryEndpoint.ExecuteAsync(string.Empty, schema, parameters, QueryLanes.Public);
        if (result.IsError) return StatusCode(result.Status, BestError.From(result.ErrorCode!, result.ErrorMessage!));
        return Ok(result.Data);
    }
}
