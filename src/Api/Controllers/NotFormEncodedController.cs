using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Windlet.Api.Controllers;

/// <summary>
/// The device and token endpoints reached with any body but a form (typically a model's first try, JSON). Their <c>[Consumes]</c>
/// would answer a bare 415 with an empty body, which a model cannot correct itself from; RFC 6749 §5.2 / RFC 8628 §3.2 say a
/// JSON <c>invalid_request</c> that names what is wrong. MVC prefers the <c>[Consumes]</c> action whenever the content type
/// matches, so these only ever answer the rest.
/// </summary>
[AllowAnonymous]
[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
public class NotFormEncodedController : ControllerBase
{
    [HttpPost("~" + DeviceAuthorizationController.DevicePath)]
    [EnableRateLimiting("public-write")]
    public IActionResult DeviceNotFormEncoded() => NotFormEncoded("client_id=best-mcp");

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
                                (string.IsNullOrEmpty(Request.ContentType) ? "this one declared no Content-Type." : $"this one was sent as {Request.ContentType}.")
        });
    }
}
