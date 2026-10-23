using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Services;

namespace Api.Controllers;

/// <summary>
/// The render provider's callback. Anonymous by nature, so it trusts nothing: the query carries the render id, the
/// tenant and an HMAC token the Renderer minted from the shared secret; the body is hostile and only three facts are
/// read from it (job id, status, output URL / error). A verified callback becomes a CompleteRender or FailRender
/// command on the Renderer's queue; the Renderer checks the job id and the tenant again.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/synion/webhooks")]
public class RenderWebhooksController(ICloudEventsHandler cloudEventsHandler, AppSettings settings, ILogger<RenderWebhooksController> logger) : ControllerBase
{
    public static string Token(string secret, string tenantId, string renderId)
    {
        using var h = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexStringLower(h.ComputeHash(Encoding.UTF8.GetBytes($"{tenantId}:{renderId}")));
    }

    public static bool Verify(string secret, string? tenantId, string? renderId, string? token)
    {
        if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(tenantId) || tenantId.Length > 64 || !Guid.TryParse(renderId, out _) || string.IsNullOrWhiteSpace(token)) return false;
        var expected = Encoding.UTF8.GetBytes(Token(secret, tenantId, renderId!.ToLowerInvariant()));
        var given = Encoding.UTF8.GetBytes(token.Trim().ToLowerInvariant());
        return expected.Length == given.Length && CryptographicOperations.FixedTimeEquals(expected, given);
    }

    [HttpPost("render")]
    public async Task<IActionResult> Render([FromQuery] string? render, [FromQuery] string? tenant, [FromQuery] string? token, [FromBody] JsonObject? body)
    {
        if (!Verify(settings.Webhooks.RenderSecret, tenant, render, token))
        {
            logger.LogInformation("Render webhook rejected: bad token");
            return Unauthorized();
        }
        var renderId = render!.ToLowerInvariant();
        var jobId = body?["id"]?.GetValue<string>()?.Trim();
        var status = body?["status"]?.GetValue<string>()?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(jobId) || jobId.Length > 128) return BadRequest();
        if (status is not ("done" or "failed"))
        {
            logger.LogInformation("Render webhook for {Render}: status {Status} ignored", renderId, status);
            return Ok();
        }
        CloudEventRequest ce;
        if (status == "done")
        {
            var url = body?["url"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) return BadRequest();
            ce = Envelope("CompleteRender", "complete-render", new JsonObject { ["CorrelationId"] = renderId, ["TenantId"] = tenant, ["JobId"] = jobId, ["OutputUrl"] = url });
        }
        else
        {
            var reason = body?["error"]?.GetValue<string>();
            ce = Envelope("FailRender", "fail-render", new JsonObject { ["CorrelationId"] = renderId, ["TenantId"] = tenant, ["JobId"] = jobId, ["Reason"] = reason is null ? null : reason[..Math.Min(reason.Length, 300)] });
        }
        await cloudEventsHandler.Process(ce, sender: CommandSender.OfSystem("render-webhook"));
        logger.LogInformation("Render webhook for {Render}: {Status} relayed", renderId, status);
        return Ok();
    }

    private static CloudEventRequest Envelope(string type, string schema, JsonObject data) => new()
    {
        Id = Guid.NewGuid().ToString(), Type = type, Source = new Uri("renderer", UriKind.Relative), DataContentType = "application/json",
        DataSchema = new Uri($"{schema}/1.0", UriKind.Relative), Data = data, Time = DateTime.UtcNow
    };
}
