using Api.Auth;
using Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Text.Json.Nodes;
using Services;

namespace Api.Controllers;

/// <summary>
/// The guest's view of ONE shared project (2026-09-15): what the site's /shared/{shareId} pages read with the guest token.
/// The same queries the owner and the agent read — one implementation behind every caller — trimmed by <see cref="GuestWire"/>.
/// Tenant and project come from the token's CLAIMS, never from the route: there is nothing here to point at another
/// project. Nothing else is served (no profile, publications, looks, sessions, support or shares) and nothing is written:
/// this controller has no POST. Route base: /api/synion/shared.
/// </summary>
[Authorize(AuthenticationSchemes = GuestTokenAuthenticationHandler.SchemeName)]
[EnableRateLimiting("guest-read")]
[Route("api/synion/shared")]
[ApiController]
public class SharedController(IDataReader dataReader, IQueryEndpoint queries) : ControllerBase
{
    /// <summary>
    /// The scope the token granted — or null. Checked in code and not left to [Authorize] alone, because the Development
    /// host runs an always-allow authorization policy: without this the guest surface would be open in dev, and a test
    /// against the dev host would prove nothing.
    /// </summary>
    private GuestGrant? Guest()
    {
        if (!User.HasClaim("AuthType", GuestTokenAuthenticationHandler.AuthType)) return null;
        var tenant = User.FindFirst("TenantId")?.Value;
        var project = User.FindFirst("ProjectId")?.Value;
        var share = User.FindFirst("ShareId")?.Value;
        return string.IsNullOrWhiteSpace(tenant) || string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(share)
            ? null
            : new GuestGrant(tenant, project, share, DateTimeOffset.MinValue);
    }

    private IActionResult NotValid() => Unauthorized(new { error = GuestGrantResolver.Refusal });

    /// <summary>
    /// One query inside the share, through <see cref="GuestSurface"/> — the same code the BEST scope
    /// (/api/best/shares/{shareId}) runs, so what a share opens and how it is narrowed is decided once. This route keeps
    /// its own shapes because the site's pages read them; only the scoping is shared.
    /// </summary>
    private async Task<IActionResult> Answer(GuestGrant g, string query, Dictionary<string, string?> parameters)
    {
        var outcome = await GuestSurface.ExecuteAsync(g, query, parameters, queries, dataReader);
        return outcome.Status switch
        {
            200 => Ok(outcome.Body),
            404 => NotFound(new { error = outcome.Error }),
            _ => StatusCode(StatusCodes.Status502BadGateway, new { error = outcome.Error })
        };
    }

    /// <summary>GET shared/share — what the page header says: the project's name and until when the link works. Never the label, never the owner.</summary>
    [HttpGet("share")]
    public async Task<IActionResult> GetShare()
    {
        if (Guest() is not { } g) return NotValid();
        var (okShare, share) = await dataReader.TryGetShareAsync(g.TenantId, g.ShareId);
        if (!okShare) return StatusCode(StatusCodes.Status502BadGateway, new { error = "The share could not be read right now." });
        if (share is null) return NotValid();
        var (okProject, project) = await dataReader.TryGetProjectAsync(g.TenantId, g.ProjectId);
        if (!okProject) return StatusCode(StatusCodes.Status502BadGateway, new { error = "The project could not be read right now." });
        return Ok(new { shareId = g.ShareId, projectId = g.ProjectId, projectName = project?.Name, projectStatus = project is null ? null : project.IsActive ? "active" : project.Status, expiresAt = share.ExpiresAt });
    }

    /// <summary>GET shared/project — get-project, trimmed.</summary>
    [HttpGet("project")]
    public Task<IActionResult> GetProject() =>
        Guest() is { } g ? Answer(g, GuestSurface.GetProject, []) : Task.FromResult(NotValid());

    /// <summary>
    /// GET shared/productions — list-productions of the shared project. status=all because this serves the guest PAGE,
    /// which folds the archived videos away under the open ones rather than dropping them; an agent on the share's BEST
    /// scope gets the query's own default instead, the open ones.
    /// </summary>
    [HttpGet("productions")]
    public Task<IActionResult> ListProductions() =>
        Guest() is { } g ? Answer(g, GuestSurface.ListProductions, new() { ["status"] = "all" }) : Task.FromResult(NotValid());

    /// <summary>
    /// GET shared/productions/{productionId} — get-production; a production of another project is not found here.
    /// Carries `prompt` as well: the text the page's "Copy as a prompt" copies, so a reader coming through the API gets
    /// the same words as one coming through the browser.
    /// </summary>
    [HttpGet("productions/{productionId}")]
    public Task<IActionResult> GetProduction(string productionId) =>
        Guest() is { } g
            ? Answer(g, GuestSurface.GetProduction, new() { ["productionId"] = productionId })
            : Task.FromResult(NotValid());

    /// <summary>GET shared/assets[?kind=&amp;status=&amp;productionId=&amp;cursor=] — one page of the shared project's library.</summary>
    [HttpGet("assets")]
    public Task<IActionResult> ListAssets([FromQuery] string? kind, [FromQuery] string? status, [FromQuery] string? productionId, [FromQuery] string? cursor) =>
        Guest() is { } g
            ? Answer(g, GuestSurface.ListAssets, new() { ["kind"] = kind, ["status"] = status, ["productionId"] = productionId, ["cursor"] = cursor })
            : Task.FromResult(NotValid());

    /// <summary>GET shared/assets/by-id?assetId= — get-asset for one asset OF THIS PROJECT, whatever its age (the logo, a production's footage).</summary>
    [HttpGet("assets/by-id")]
    public Task<IActionResult> GetAsset([FromQuery] string? assetId) =>
        Guest() is { } g ? Answer(g, GuestSurface.GetAsset, new() { ["assetId"] = assetId }) : Task.FromResult(NotValid());

    /// <summary>GET shared/scripts — list-scripts of the shared project (intents trimmed).</summary>
    [HttpGet("scripts")]
    public Task<IActionResult> ListScripts() =>
        Guest() is { } g ? Answer(g, GuestSurface.ListScripts, []) : Task.FromResult(NotValid());
}
