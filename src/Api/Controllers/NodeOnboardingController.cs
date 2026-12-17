using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CloudEventData;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Api.Controllers;

/// <summary>
/// Where a machine claims its onboarding (Windlet.Ui#29): it brings the one-time token of its startup script and the SHA-256 hash of a
/// key it made itself, and the edge sends the claim to Windlet.Market (claim-onboarding) once the token is the node's, unspent and
/// unexpired, on the fleet or on any account: the token is what proves it. Answered once the node opens with that key. The same token with the same hash again answers the same (the machine
/// restarted before it heard); any other token, a spent one or one past its expiry is refused alike, naming nothing. The key never
/// reaches the platform, nor is the token kept or logged.
/// </summary>
[AllowAnonymous]
[ApiController]
public class NodeOnboardingController(
    IMarketStore market,
    ICloudEventsHandler cloudEventsHandler,
    AppSettings settings,
    ILogger<NodeOnboardingController> logger) : ControllerBase
{
    public sealed record Claim(
        [property: JsonPropertyName("account")] string? Account,
        [property: JsonPropertyName("node")] string? Node,
        [property: JsonPropertyName("token")] string? Token,
        [property: JsonPropertyName("key_hash")] string? KeyHash);

    [HttpPost("~" + NodeOnboarding.ClaimPath)]
    [EnableRateLimiting("onboarding")]
    public async Task<IActionResult> ClaimAsync([FromBody] Claim? claim)
    {
        Response.Headers.CacheControl = "no-store";
        if (claim is null || string.IsNullOrWhiteSpace(claim.Node) || string.IsNullOrWhiteSpace(claim.Token))
            return BadRequest(BestError.From("INVALID_REQUEST", "Send account, node, token and key_hash as the startup script set them: WINDLET_NODE_MEMBER_ACCOUNT, WINDLET_NODE_MEMBER_NODE, WINDLET_NODE_MEMBER_ONBOARDING_TOKEN, and the SHA-256 hex of the key the node made."));
        if (claim.KeyHash is not { Length: 64 } keyHash || !keyHash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return BadRequest(BestError.From("INVALID_REQUEST", "key_hash: the SHA-256 of the node's own key, 64 lowercase hex characters; never the key."));
        if (claim.Account is not { Length: > 0 and <= 64 } account) return Refused();

        var (read, node) = await market.TryGetNodeAsync(account, claim.Node);
        if (!read) return Unavailable();
        if (node is null) return Refused();
        if (node.KeyHash == keyHash && node.Status is not NodeStatuses.Retired) return Ok(Joined(account, node.Name));
        if (node.Status != NodeStatuses.Onboarding || node.TokenHash != Keys.Sha256Hex(claim.Token) || node.ExpiresAt is not { } expires || expires <= DateTime.UtcNow)
            return Refused();

        try
        {
            await cloudEventsHandler.Process(new CloudEventRequest
            {
                Id = Guid.NewGuid().ToString(),
                Type = "ClaimOnboarding",
                Source = new Uri("platform", UriKind.Relative),
                DataContentType = "application/json",
                DataSchema = new Uri("claim-onboarding/1.0", UriKind.Relative),
                Data = new JsonObject { ["TenantId"] = account, ["Node"] = node.Name, ["TokenHash"] = node.TokenHash, ["KeyHash"] = keyHash, ["Opens"] = account != settings.FleetTenantId }
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "ClaimOnboarding could not be dispatched for node {Node}", node.Id);
            return Unavailable();
        }
        // The node's door finds its key by search: answered once the search finds it, so the node's first report opens.
        if (!await Settle.UntilAsync(async () => (await market.TryFindNodeByKeyHashAsync(keyHash)) is (true, { } found) && found.Id == node.Id,
                TimeSpan.FromSeconds(Math.Max(1, settings.SettleSeconds)), HttpContext.RequestAborted))
            return Unavailable();
        logger.LogInformation("Node {Node} claimed its onboarding", node.Id);
        return Ok(Joined(account, node.Name));
    }

    private JsonObject Joined(string account, string node) => new()
    {
        ["node"] = node,
        ["account"] = account,
        ["endpoint"] = $"{Request.Scheme}://{Request.Host}/api/best/tenants/{account}",
        ["note"] = "Onboarded: the key whose hash you sent opens this node's surface (X-Api-Key). Keep it; the token is spent."
    };

    private ObjectResult Refused() => StatusCode(StatusCodes.Status401Unauthorized,
        BestError.From("INVALID_TOKEN", "This onboarding token is not valid: it is spent, expired or not this node's. Ask whoever sent onboard-node for a new startup script."));

    private ObjectResult Unavailable() => StatusCode(StatusCodes.Status503ServiceUnavailable,
        BestError.From("UNAVAILABLE", "The onboarding could not be confirmed; send the same claim again in a moment."));
}
