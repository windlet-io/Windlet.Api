using Api.Baas.Services;
using Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Api.Baas.Controllers;

/// <summary>
/// THE PUBLIC SURFACE (BEST 0.9.11). Route base: /api/best/public — the service the root manifest declares with
/// <c>"authentication": { "type": "none" }</c>. It answers without a credential and holds what a person should hear
/// before they approve an agent: one query, get-onboarding-info. No commands and no workflows: an agent obtains its
/// credential at the device authorization endpoint (<see cref="DeviceAuthorizationController"/>), which is not a BEST
/// operation at all.
///
/// It replaces the surface hosted under the constant tenant id <c>public</c> (<see cref="PublicOnboardingController"/>),
/// which still answers for the clients that know it and is no longer advertised: a tenant id names a real scope.
/// </summary>
[AllowAnonymous]
[Route(PublicPath)]
[ApiController]
[EnableRateLimiting("public-read")]
public class PublicSurfaceController(PublicQueryEndpoint queryEndpoint) : ControllerBase
{
    public const string PublicPath = "api/best/public";

    /// <summary>What this surface opens. The registration queries stay with the older surface, where the older grant lives.</summary>
    private static readonly string[] Opened = ["get-onboarding-info"];

    private string BaseUrl => $"{Request.Scheme}://{Request.Host}/{PublicPath}";

    private static bool Opens(string schema) => Opened.Contains(schema, StringComparer.OrdinalIgnoreCase);

    /// <summary>The endpoint the manifest advertises, answering for itself.</summary>
    [HttpGet("")]
    public IActionResult Index() => Ok(new
    {
        service = WellKnownController.OnboardingServiceId,
        paths = new { queries = $"{BaseUrl}/queries" }
    });

    [HttpGet("queries")]
    public IActionResult GetQueryCatalogue() => Ok(new
    {
        queries = queryEndpoint.GetCatalogue(string.Empty, $"{BaseUrl}/queries").Where(e => Opens(e.Schema)).ToArray()
    });

    [HttpGet("queries/{schema}/{version}")]
    public IActionResult GetQuerySchema(string schema, string version)
    {
        var json = Opens(schema) ? queryEndpoint.GetSchema(schema, version) : null;
        return json is null
            ? NotFound(BestError.From("SCHEMA_NOT_FOUND", $"No query schema found for '{schema}/{version}'"))
            : Content(ServedSchema.Query(json, schema, new Dictionary<string, string[]>()), "application/schema+json");
    }

    [HttpGet("queries/{schema}")]
    public async Task<IActionResult> ExecuteQuery(string schema)
    {
        if (!Opens(schema)) return NotFound(BestError.From("QUERY_NOT_FOUND", $"No query '{schema}' on the public surface."));
        var result = await queryEndpoint.ExecuteAsync(Contracts.Model.Accounting.PublicTenant.Id, schema, new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase));
        if (result.IsNotFound) return NotFound(BestError.From(result.ErrorCode!, result.ErrorMessage!));
        if (result.IsError) return BadRequest(BestError.From(result.ErrorCode!, result.ErrorMessage!));
        return Ok(result.Data);
    }
}
