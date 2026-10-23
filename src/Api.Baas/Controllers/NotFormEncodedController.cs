using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Api.Baas.Controllers;

/// <summary>
/// The device and token endpoints (<see cref="DeviceAuthorizationController"/>, <see cref="BestAuthController"/>)
/// reached with any body but a form — typically a model's first try, JSON. Their <c>[Consumes]</c> answered a
/// bare 415 with an empty body, which a model cannot correct itself from. BEST (Agent Registration, "Errors")
/// and RFC 6749 §5.2 / RFC 8628 §3.2 say: a JSON <c>invalid_request</c> that names what is wrong. MVC prefers
/// the <c>[Consumes]</c> action whenever the content type matches, so these only ever answer the rest — and each
/// keeps the budget of the form action on its route, so a JSON call never spends another endpoint's allowance.
/// Routing-only: hidden from the API description, which would otherwise list each route twice.
/// </summary>
[AllowAnonymous]
[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
public class NotFormEncodedController : ControllerBase
{
    /// <summary>The device endpoint's own budget, as <see cref="DeviceAuthorizationController.Authorize"/>.</summary>
    [HttpPost("~" + DeviceAuthorizationController.DevicePath)]
    [EnableRateLimiting("public-write")]
    public IActionResult DeviceNotFormEncoded() => NotFormEncoded("client_id=best-mcp");

    /// <summary>No endpoint policy: the token action has none (the global limiter covers both).</summary>
    [HttpPost("~" + AdminDeviceAuthorizationController.DevicePath)]
    [EnableRateLimiting("public-write")]
    public IActionResult AdminDeviceNotFormEncoded() => NotFormEncoded("client_id=best-mcp");

    [HttpPost("~" + BestAuthController.TokenPath)]
    public IActionResult TokenNotFormEncoded() => NotFormEncoded($"grant_type={BestAuthController.DeviceCodeGrant}&device_code=…");

    private IActionResult NotFormEncoded(string example)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        return BadRequest(new
        {
            error = "invalid_request",
            error_description = $"This endpoint takes a form-encoded body (Content-Type: application/x-www-form-urlencoded, e.g. {example}), " +
                                "as OAuth requires (RFC 6749, RFC 8628) — " +
                                (string.IsNullOrEmpty(Request.ContentType)
                                    ? "this one declared no Content-Type."
                                    : $"this one was sent as {Request.ContentType}.")
        });
    }
}
