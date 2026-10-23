using Api.Baas.Auth;
using Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Api.Baas.Controllers;

/// <summary>
/// The root of the tenant surfaces - the manifest's <c>http.endpoint</c> for the studio - is not a surface of its own: a
/// key opens ONE account, at <c>/api/best/tenants/{tenantId}</c>. It answered an empty 404, and an agent that kept only its
/// key (a plain assistant after a restart, seen live on dotQuant) concluded it had no account at all. BEST 0.9.16
/// (Multi-Tenancy rule 6): with a key it answers the account that key opens; without one, or with a key of no account, the
/// same 401 every tenant path gives, naming the way in. Rate-limited like the public reads; never cached.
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
        Response.Headers.CacheControl = "no-store";   // every answer here is about one caller's key
        if (!Request.Headers.TryGetValue(AuthConstants.ApiKeyHeaderName, out var sent) || string.IsNullOrWhiteSpace(sent))
            return Challenge();   // NO_API_KEY - the device flow is the way in (ApiKeyAuthenticationHandler)

        var (found, tenantId) = await dataReader.TryFindTenantByApiKeyHashAsync(AuthConstants.Sha256Hex(sent.ToString()));
        if (!found)
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                BestError.From("UNAVAILABLE", "The account lookup is unavailable right now: retry in a few seconds."));
        if (tenantId is null)
            return Challenge();   // INVALID_API_KEY - a key of no account (replaced, or never issued)

        var origin = $"{Request.Scheme}://{Request.Host}";
        return Ok(new
        {
            tenants = new[]
            {
                new { tenant_id = tenantId, endpoint = $"{origin}/{Path}/{tenantId}", manifest = $"{origin}/.well-known/best/{tenantId}" }
            },
            note = "This root is not a surface of its own: a key opens ONE account. Call that account's endpoint with the same key, " +
                   "and read its manifest for what you can do there."
        });
    }
}
