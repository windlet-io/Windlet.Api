using System.Text.Json;
using Microsoft.Extensions.Logging;
using Stripe;
using Stripe.Checkout;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Payments;

/// <summary>
/// The payment provider: Stripe, on a restricted key that writes Checkout Sessions, the Customer Portal's sessions and Customers. A top-up is a Checkout Session
/// in payment mode, tax added on top by Stripe Tax, its invoice made at purchase, its id the payment's reference; the card is typed on Stripe's page, and no
/// card, brand or digits ever reach this host. A notification's fields are read off its raw JSON, so its shape is the event's and not this SDK's version.
/// The only file of the API that names the provider.
/// </summary>
public sealed class StripePaymentProvider(IStripeClient client, PaymentsSettings settings, ILogger<StripePaymentProvider> logger) : IPaymentProvider
{
    public const string TenantKey = "windlet_tenant";
    public const string ByKey = "windlet_by";

    public string SignatureHeader => "Stripe-Signature";

    public async Task<string> SaveCustomerAsync(string tenant, string? knownRef, BillingIdentity identity) => await Asking(async () =>
    {
        var customers = new CustomerService(client);
        // Always the same parameters under the key: one customer per tenant however many ask at once, the identity written by the update alone.
        var id = knownRef ?? await FindAsync(tenant) ?? (await customers.CreateAsync(
            new CustomerCreateOptions { Metadata = new() { [TenantKey] = tenant } },
            new RequestOptions { IdempotencyKey = $"customer-{tenant}" })).Id;
        await customers.UpdateAsync(id, new CustomerUpdateOptions
        {
            Name = identity.LegalName,
            Email = identity.BillingEmail,
            Address = new AddressOptions
            {
                Line1 = identity.AddressLines.FirstOrDefault(),
                Line2 = identity.AddressLines.Count > 1 ? string.Join(", ", identity.AddressLines.Skip(1)) : string.Empty,
                PostalCode = identity.PostalCode ?? string.Empty,
                State = identity.State ?? string.Empty,
                Country = identity.Country
            }
        });
        return id;
    });

    private async Task<string?> FindAsync(string tenant)
    {
        var found = await new CustomerService(client).SearchAsync(new CustomerSearchOptions
        {
            Query = $"metadata['{TenantKey}']:'{tenant.Replace("\\", "\\\\").Replace("'", "\\'")}'",
            Limit = 1
        });
        return found.Data.FirstOrDefault()?.Id;
    }

    public async Task<OpenedTopUp> OpenTopUpAsync(TopUpRequest request) => await Asking(async () =>
    {
        var metadata = new Dictionary<string, string> { [TenantKey] = request.Tenant, [ByKey] = request.By };
        var invoice = new SessionInvoiceCreationInvoiceDataOptions { Metadata = new Dictionary<string, string> { [TenantKey] = request.Tenant } };
        // Set only when there is one: a property set to null is sent as an empty value.
        if (request.RegistrationNumber is { Length: > 0 } number)
            invoice.CustomFields = [new SessionInvoiceCreationInvoiceDataCustomFieldOptions { Name = "Customer's registration number", Value = number }];
        var session = await new SessionService(client).CreateAsync(new SessionCreateOptions
        {
            Mode = "payment",
            Customer = request.CustomerRef,
            ClientReferenceId = request.Tenant,
            PaymentMethodTypes = ["card"],
            SuccessUrl = request.SuccessUrl,
            CancelUrl = request.CancelUrl,
            Metadata = metadata,
            PaymentIntentData = new SessionPaymentIntentDataOptions { Metadata = metadata },
            AutomaticTax = new SessionAutomaticTaxOptions { Enabled = settings.AutomaticTax },
            InvoiceCreation = new SessionInvoiceCreationOptions { Enabled = true, InvoiceData = invoice },
            LineItems =
            [
                new SessionLineItemOptions
                {
                    Quantity = 1,
                    PriceData = new SessionLineItemPriceDataOptions
                    {
                        Currency = request.Currency.ToLowerInvariant(),
                        UnitAmount = request.AmountCents,
                        TaxBehavior = "exclusive",
                        ProductData = new SessionLineItemPriceDataProductDataOptions { Name = settings.ProductName }
                    }
                }
            ]
        }, new RequestOptions { IdempotencyKey = request.IdempotencyKey });
        return new OpenedTopUp(session.Id, session.Url, session.ExpiresAt == default ? null : DateTime.SpecifyKind(session.ExpiresAt, DateTimeKind.Utc));
    });

    public Task<string> OpenPortalAsync(string customerRef, string returnUrl) => Asking(async () =>
        (await new Stripe.BillingPortal.SessionService(client).CreateAsync(new Stripe.BillingPortal.SessionCreateOptions { Customer = customerRef, ReturnUrl = returnUrl })).Url);

    public async Task<PaymentSplit?> FindPaymentAsync(string charge) => await Asking(async () =>
    {
        var sessions = await new SessionService(client).ListAsync(new SessionListOptions { PaymentIntent = charge, Limit = 1 });
        return sessions.Data.FirstOrDefault() is { } session
               && session.Metadata?.GetValueOrDefault(TenantKey) is { Length: > 0 } tenant
               && session.AmountSubtotal is { } subtotal && session.AmountTotal is { } total
            ? new PaymentSplit(session.Id, tenant, subtotal, total)
            : null;
    });

    public PaymentNotification ReadNotification(string body, string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature)) throw new PaymentNotificationRefusedException("no signature");
        try
        {
            // Throws on any signature that does not hold, or one too old, so a recorded notification cannot be replayed from outside. Its parse is not used.
            EventUtility.ConstructEvent(body, signature, settings.WebhookSecret, throwOnApiVersionMismatch: false);
        }
        catch (Exception ex) when (ex is StripeException or JsonException or FormatException or ArgumentException)
        {
            throw new PaymentNotificationRefusedException(ex.GetType().Name);
        }
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var id = Text(root, "id") ?? throw new PaymentNotificationRefusedException("no id");
        var kind = Text(root, "type") ?? "";
        var at = root.TryGetProperty("created", out var created) && created.TryGetInt64(out var seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : DateTime.UtcNow;
        var data = root.TryGetProperty("data", out var d) && d.TryGetProperty("object", out var o) ? o : default;
        return kind switch
        {
            "checkout.session.completed" when Text(data, "payment_status") == "paid" && Number(data, "amount_subtotal") is { } subtotal => new PaymentConfirmed(
                id, at, Metadata(data, TenantKey), Text(data, "id") ?? "", subtotal, (Text(data, "currency") ?? "").ToUpperInvariant(), Text(data, "customer"), Text(data, "invoice"), Metadata(data, ByKey)),
            "refund.created" when Text(data, "status") is not ("failed" or "canceled") && Reversal(data) is { } refund => new PaymentTakenBack(
                id, at, refund.Ref, refund.Charge, refund.Cents, Metadata(data, "reason") ?? Text(data, "reason") ?? "refunded"),
            "refund.failed" when Reversal(data) is { } refund => new PaymentGivenBack(id, at, refund.Ref, refund.Charge, refund.Cents, "the refund failed"),
            "charge.dispute.funds_withdrawn" when Reversal(data) is { } dispute => new PaymentTakenBack(
                id, at, dispute.Ref, dispute.Charge, dispute.Cents, Text(data, "reason") is { } reason ? $"the dispute was opened: {reason}" : "the dispute was opened"),
            "charge.dispute.funds_reinstated" when Reversal(data) is { } dispute => new PaymentGivenBack(id, at, dispute.Ref, dispute.Charge, dispute.Cents, "the dispute was won"),
            _ => new PaymentNotificationIgnored(id, at, kind)
        };
    }

    private static (string Ref, string Charge, long Cents)? Reversal(JsonElement data) =>
        Text(data, "id") is { } reference && Text(data, "payment_intent") is { } charge && Number(data, "amount") is { } cents ? (reference, charge, cents) : null;

    private static string? Text(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static long? Number(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static string? Metadata(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty("metadata", out var m) ? Text(m, name) : null;

    /// <summary>The provider's failures in the seam's terms. Its message goes to the log, unless it is about the key: the key's own words stay out.</summary>
    private async Task<T> Asking<T>(Func<Task<T>> ask)
    {
        try
        {
            return await ask();
        }
        catch (StripeException ex)
        {
            var code = ex.StripeError?.Code ?? ex.StripeError?.Type ?? "no code";
            logger.LogError("The payment provider refused: HTTP {Status}, {Code}: {Message}", (int)ex.HttpStatusCode, code, ex.HttpStatusCode == System.Net.HttpStatusCode.Unauthorized ? "the key was refused" : ex.StripeError?.Message);
            throw new PaymentProviderException(code switch
            {
                "customer_tax_location_invalid" => PaymentFailure.TaxLocation,
                "idempotency_key_in_use" => PaymentFailure.ReusedId,
                _ when ex.StripeError?.Type == "idempotency_error" => PaymentFailure.ReusedId,
                _ => PaymentFailure.Unavailable
            }, code);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogError("The payment provider is unreachable: {Error}", ex.GetBaseException().Message);
            throw new PaymentProviderException(PaymentFailure.Unavailable, "unreachable");
        }
    }
}
