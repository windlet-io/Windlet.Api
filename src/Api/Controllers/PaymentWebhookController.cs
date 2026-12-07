using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services.Platform;

namespace Windlet.Api.Controllers;

/// <summary>
/// Where the payment provider says what happened to a payment (Windlet.Ui#96): the one anonymous route of the payments, on no catalogue, not part of the BEST surface.
/// Its signature opens it and nothing else does; one that does not hold is refused and appends nothing. A host without a provider's key has no such route.
/// </summary>
[AllowAnonymous]
[ApiController]
public class PaymentWebhookController(PaymentWebhook webhook, ILogger<PaymentWebhookController> logger, IPaymentProvider? provider = null) : ControllerBase
{
    private const int MostBytes = 1024 * 1024;

    [HttpPost("~" + PaymentWebhook.Path)]
    [RequestSizeLimit(MostBytes)]
    public async Task<IActionResult> ReceiveAsync()
    {
        Response.Headers.CacheControl = "no-store";
        if (provider is null) return NotFound(BestError.From("NOT_FOUND", "This host takes no payment."));
        // The signature is over these exact bytes.
        using var reader = new StreamReader(Request.Body);
        var body = await reader.ReadToEndAsync(HttpContext.RequestAborted);
        PaymentNotification notification;
        try
        {
            notification = provider.ReadNotification(body, Request.Headers[provider.SignatureHeader].FirstOrDefault());
        }
        catch (PaymentNotificationRefusedException ex)
        {
            logger.LogWarning("A payment notification was refused: {Why}", ex.Message);
            return BadRequest(BestError.From("INVALID_SIGNATURE", "This notification's signature does not hold."));
        }
        await webhook.TakeAsync(notification);
        return Ok(new { received = true });
    }
}
