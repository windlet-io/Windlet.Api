using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;

namespace Windlet.Services.Platform;

/// <summary>
/// What a verified notification of the payment provider becomes (spec#203): the platform's commands to Windlet.Accounting, each fact taken once by the provider's
/// own reference, so a redelivery appends nothing. The balance is what the cash cost before tax, so what left a charge, tax included, is brought back to its share
/// of the cash, rounded down so it never takes more than was bought. A failure throws and the host answers 503, so the provider sends it again; what is
/// not the platform's is logged and answered as taken.
/// </summary>
public sealed class PaymentWebhook(ICloudEventsHandler handler, ILogger<PaymentWebhook> logger, IPaymentProvider? provider = null)
{
    public const string Path = "/api/best/webhooks/payments";
    public const string SenderId = "payment-webhook";
    private const string TopUp = "top-up";

    public async Task TakeAsync(PaymentNotification notification)
    {
        try
        {
            switch (notification)
            {
                case PaymentConfirmed confirmed: await BoughtAsync(confirmed); break;
                case PaymentTakenBack taken: await TakenBackAsync(taken); break;
                case PaymentGivenBack given: await GivenBackAsync(given); break;
                case PaymentNotificationIgnored ignored:
                    logger.LogInformation("Payment notification {Id} of kind {Kind}: nothing the platform takes", ignored.Id, ignored.Kind);
                    break;
            }
        }
        catch (PaymentProviderException ex)
        {
            logger.LogError("Payment notification {Id} could not be taken: the provider answered {Code}", notification.Id, ex.Message);
            throw new PlatformUnavailableException("The payment could not be read; send it again.");
        }
    }

    private async Task BoughtAsync(PaymentConfirmed e)
    {
        if (e.Tenant is null || e.CustomerRef is null || e.PaymentRef.Length == 0 || e.SubtotalCents <= 0)
        {
            logger.LogError("Payment notification {Id} names no account or customer or holds no amount: no top-up of the platform's, nothing recorded", e.Id);
            return;
        }
        await SendAsync(e.Id, "record-cash-bought", "RecordCashBought", new JsonObject
        {
            ["TenantId"] = e.Tenant,
            ["PaymentRef"] = e.PaymentRef,
            ["Amount"] = e.SubtotalCents * PaymentCommands.MillionthsPerCent,
            ["Currency"] = e.Currency,
            ["Kind"] = TopUp,
            ["CustomerRef"] = e.CustomerRef,
            ["InvoiceRef"] = e.InvoiceRef,
            ["BoughtBy"] = e.By ?? e.Tenant,
            ["At"] = Stamp(e.At)
        });
    }

    private async Task TakenBackAsync(PaymentTakenBack e)
    {
        if (await SplitAsync(e.Id, e.Charge, e.GrossCents) is { } part)
            await SendTakenBackAsync(e.Id, part.Payment, part.Cash, e.Ref, e.Reason, e.At);
    }

    /// <summary>Taken back first, in case the notification that took it has not come yet: taken once by its reference either way, and what comes back needs it.</summary>
    private async Task GivenBackAsync(PaymentGivenBack e)
    {
        if (await SplitAsync(e.Id, e.Charge, e.GrossCents) is not { } part) return;
        // A second before what brought it back: both are one fact's two ends under one reference, and the history orders and pages by time and reference alone.
        await SendTakenBackAsync($"{e.Id}-taken", part.Payment, part.Cash, e.Ref, e.Reason, e.At.AddSeconds(-1));
        await SendAsync(e.Id, "record-cash-restored", "RecordCashRestored", new JsonObject
        {
            ["TenantId"] = part.Payment.Tenant,
            ["Ref"] = e.Ref,
            ["Amount"] = part.Cash,
            ["Reason"] = e.Reason,
            ["At"] = Stamp(e.At)
        });
    }

    private Task SendTakenBackAsync(string id, PaymentSplit payment, long cash, string reference, string reason, DateTime at) =>
        SendAsync(id, "record-cash-taken-back", "RecordCashTakenBack", new JsonObject
        {
            ["TenantId"] = payment.Tenant,
            ["Ref"] = reference,
            ["PaymentRef"] = payment.PaymentRef,
            ["Amount"] = cash,
            ["Reason"] = reason,
            ["At"] = Stamp(at)
        });

    private async Task<(PaymentSplit Payment, long Cash)?> SplitAsync(string id, string charge, long grossCents)
    {
        if (provider is null) return null;
        if (await provider.FindPaymentAsync(charge) is not { } payment)
        {
            logger.LogInformation("Payment notification {Id}: its charge is no top-up of the platform's", id);
            return null;
        }
        var cash = CashOf(grossCents, payment);
        if (cash <= 0)
        {
            logger.LogError("Payment notification {Id} takes no cash of payment {Payment}: nothing recorded", id, payment.PaymentRef);
            return null;
        }
        return (payment, cash);
    }

    /// <summary>What these cents of a charge were in cash before tax, in whole millionths, rounded down.</summary>
    public static long CashOf(long grossCents, PaymentSplit payment) =>
        payment.TotalCents <= 0 ? 0 : (long)((Int128)grossCents * payment.SubtotalCents * PaymentCommands.MillionthsPerCent / payment.TotalCents);

    private async Task SendAsync(string id, string schema, string type, JsonObject data)
    {
        await handler.Process(new CloudEventRequest
        {
            Id = id,
            Type = type,
            Source = new Uri("platform", UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri($"{schema}/1.0", UriKind.Relative),
            Data = data
        }, sender: CommandSender.OfSystem(SenderId));
    }

    private static string Stamp(DateTime at) => DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ");
}
