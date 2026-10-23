using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Windlet.Api.Auth;
using Windlet.Contracts;

namespace Windlet.Api.Controllers;

/// <summary>
/// The root of the tenant surfaces, the manifest's <c>http.endpoint</c> for the platform, is not a surface of its own: a key
/// opens ONE account at <c>/api/best/tenants/{tenantId}</c>. BEST 0.9.16 (Multi-Tenancy rule 6): with a key it answers the
/// account that key opens; without one, or with a key of no account, the same 401 every tenant path gives, naming the way in.
/// </summary>
[AllowAnonymous]
[ApiController]
public class TenantsRootController(IDataReader dataReader) : ControllerBase
{
    public const string Path = "api/best/tenants";

    [HttpGet("~/" + Path)]
    [EnableRateLimiting("public-read")]
    public async Task<IActionResult> Get()
    {
        Response.Headers.CacheControl = "no-store";
        if (!Request.Headers.TryGetValue(AuthConstants.ApiKeyHeaderName, out var sent) || string.IsNullOrWhiteSpace(sent))
            return Challenge(ApiKeyAuthenticationHandler.SchemeName);

        var (found, tenantId) = await dataReader.TryFindTenantByApiKeyHashAsync(AuthConstants.Sha256Hex(sent.ToString()));
        if (!found)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The account lookup is unavailable right now: retry in a few seconds."));
        if (tenantId is null)
            return Challenge(ApiKeyAuthenticationHandler.SchemeName);

        var origin = $"{Request.Scheme}://{Request.Host}";
        return Ok(new
        {
            tenants = new[] { new { tenant_id = tenantId, endpoint = $"{origin}/{Path}/{tenantId}", manifest = $"{origin}/.well-known/best/{tenantId}" } },
            note = "This root is not a surface of its own: a key opens ONE account. Call that account's endpoint with the same key, and read its manifest for what you can do there."
        });
    }
}
