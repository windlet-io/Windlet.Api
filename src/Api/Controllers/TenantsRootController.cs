using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Windlet.Services.Platform;
using Windlet.Api.Auth;
using Windlet.Contracts;

namespace Windlet.Api.Controllers;

/// <summary>
/// The root of the tenant surfaces, the manifest's <c>http.endpoint</c> for the platform, is not a surface of its own: a key
/// opens ONE account at <c>/api/best/tenants/{tenantId}</c>, and the workspaces its person is in. BEST 0.9.16 (Multi-Tenancy rule 6):
/// with a key it answers the accounts that key opens; without one, or with a key of no account, the same 401 every tenant path gives, naming the way in.
/// </summary>
[AllowAnonymous]
[ApiController]
public class TenantsRootController(IDataReader dataReader, KeyUses keyUses) : ControllerBase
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
        object Entry(string id, string? kind = null, string? name = null, string? role = null) =>
            new { tenant_id = id, kind, name, role, endpoint = $"{origin}/{Path}/{id}", manifest = $"{origin}/.well-known/best/{id}" };
        var tenants = new List<object> { Entry(tenantId) };
        // A node's key opens its account alone; an agent's key opens the workspaces its person is in too.
        var (accountRead, account) = await dataReader.TryGetAccountAsync(tenantId);
        if (!accountRead) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The account lookup is unavailable right now: retry in a few seconds."));
        if (account is not null && account.OpensWith(AuthConstants.Sha256Hex(sent.ToString())))
        {
            _ = keyUses.Note(tenantId, AuthConstants.Sha256Hex(sent.ToString()));
            var (read, memberships) = await dataReader.TryGetMembershipsAsync(tenantId);
            if (!read) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The account lookup is unavailable right now: retry in a few seconds."));
            tenants.AddRange(memberships.OrderBy(m => m.JoinedAt).Select(m => Entry(m.WorkspaceId, Windlet.Contracts.Model.Platform.AccountKinds.Workspace, m.WorkspaceName, m.Role)));
        }
        return Ok(new
        {
            tenants,
            note = "This root is not a surface of its own: a key opens ONE account, its person's own, and the workspaces that person is in. Call the endpoint of the one you mean with the same key (with best-cli, --tenant <tenant_id> on the same connection), and read its manifest for what you can do there."
        });
    }
}
