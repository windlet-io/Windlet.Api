using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// The commands the edge answers itself with the payment provider (Windlet.Ui#96): a payment page's link, a portal's link. They append nothing: what is bought is
/// the provider's word alone, on the webhook. Refused in words first: a top-up needs the billing identity it invoices, whole cents and the platform's bounds.
/// </summary>
public sealed class PaymentCommands(IAccountStore store, Menu menu, CommandAnswers answers, AppSettings settings, ILogger<PaymentCommands> logger, IPaymentProvider? provider = null) : IMessageSender
{
    public const long MillionthsPerCent = 10_000;

    private static readonly HashSet<string> Commands = new(StringComparer.OrdinalIgnoreCase) { "start-top-up", "open-payment-portal" };

    /// <summary>Every command of the payment surface: a host without a provider's key serves none of them.</summary>
    public static readonly IReadOnlySet<string> Surface = new HashSet<string>(Commands, StringComparer.OrdinalIgnoreCase) { "refund-cash", "record-cash-bought", "record-cash-taken-back", "record-cash-restored", "set-billing-identity" };

    public static bool Takes(string? schema) => schema is not null && Commands.Contains(schema);

    public async Task SendAsync(CloudEventRequest request)
    {
        var (schema, _) = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString());
        if (!Takes(schema)) throw new InvalidPayloadException($"The payments take no '{schema}'.");
        var data = request.Data as JsonObject ?? throw new InvalidPayloadException("The command carries no data.");
        if (provider is null) throw new PlatformUnavailableException("The platform takes no payment on this host.");
        try
        {
            if (string.Equals(schema, "start-top-up", StringComparison.OrdinalIgnoreCase)) await StartTopUpAsync(request, data, provider);
            else await OpenPortalAsync(request, data, provider);
        }
        catch (PaymentProviderException ex)
        {
            logger.LogError("{Schema} was refused by the payment provider: {Code}", schema, ex.Message);
            throw ex.Failure switch
            {
                PaymentFailure.TaxLocation => new InvalidPayloadException("billing_identity: the payment page cannot place this address for tax: set the billing identity again with its PostalCode, and its State where the country has them (the US and Canada among them), then top up again. Nothing was charged."),
                PaymentFailure.ReusedId => new InvalidPayloadException("This command's id already opened a page with something else, or the billing identity changed since: send it again with a new id."),
                _ => new PlatformUnavailableException("The payment page could not be opened; try again in a moment. Nothing was charged.")
            };
        }
    }

    private async Task StartTopUpAsync(CloudEventRequest request, JsonObject data, IPaymentProvider payments)
    {
        var tenant = Text(data, "TenantId") ?? throw new InvalidPayloadException("TenantId: the account that buys the cash.");
        if (data["Amount"] is not JsonValue given || !given.TryGetValue<long>(out var amount))
            throw new InvalidPayloadException("Amount must be a whole number of millionths of the menu's currency, written without a fraction or an exponent (50000000 is 50.00).");
        if (amount % MillionthsPerCent != 0)
            throw new InvalidPayloadException($"Amount: {amount} is not a whole cent: send a multiple of {MillionthsPerCent} (50000000 is 50.00).");
        if (string.Equals(tenant.Trim(), settings.FleetTenantId.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidPayloadException("TenantId: the fleet's account takes no cash: it orders nothing.");

        var (settingsRead, set) = await store.TryGetPlatformSettingsAsync();
        if (!settingsRead) throw new PlatformUnavailableException("The platform's settings could not be read; try again in a moment.");
        var (least, most) = (PlatformSettings.Value(set, PlatformSettings.FundingMinTopUp), PlatformSettings.Value(set, PlatformSettings.FundingMaxTopUp));
        if (amount < least || amount > most)
            throw new InvalidPayloadException($"Amount: a top-up is between {least} and {most} millionths of {menu.Currency} ({Money(least)} to {Money(most)}), before tax.");

        var (read, account) = await store.TryGetAccountAsync(tenant);
        if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
        if (account is null) throw new InvalidPayloadException("This account is not open yet: sign in on the website once, then try again.");
        if (account.ClosedAt is not null) throw new InvalidPayloadException("This account is closed, so it buys no cash.");
        if (account.Billing is not { } identity)
            throw new InvalidPayloadException("billing_identity: this account has none, and it is what the invoice names: send set-billing-identity first (on a workspace its owner does), then send this again. get-account reads it.");

        var (cashRead, cash) = await store.TryGetCashAsync(tenant);
        if (!cashRead) throw new PlatformUnavailableException("The account's cash could not be read; try again in a moment.");

        var customer = await payments.SaveCustomerAsync(tenant, cash?.CustomerRef, identity);
        var page = BillPage(tenant);
        var opened = await payments.OpenTopUpAsync(new TopUpRequest($"start-top-up-{tenant}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.Id)))}", tenant, customer, amount / MillionthsPerCent, menu.Currency,
            identity.RegistrationNumber, Text(data, CommandSender.IdField) ?? tenant, page, page));
        logger.LogInformation("A payment page was opened for account {Tenant}: {Payment}", tenant, opened.PaymentRef);
        // What the 201 echoes and CashBought is correlated by, so the caller can filter the stream by it.
        data["CorrelationId"] = opened.PaymentRef;
        answers.PutPlain(request.Id, new JsonObject
        {
            ["url"] = opened.Url,
            ["payment_ref"] = opened.PaymentRef,
            ["amount"] = amount,
            ["currency"] = menu.Currency,
            ["expires_at"] = opened.ExpiresAt?.ToString("O"),
            ["note"] = "Give the person this link: it opens the payment page, where tax is added on top of amount and they pay. Nothing is charged and no cash moves until they do. CashBought on the event stream, correlated by payment_ref, tells it, with the amount before tax; get-cash then reads it. A link past expires_at opens nothing: start another."
        });
    }

    private async Task OpenPortalAsync(CloudEventRequest request, JsonObject data, IPaymentProvider payments)
    {
        var tenant = Text(data, "TenantId") ?? throw new InvalidPayloadException("TenantId: the account.");
        var (read, cash) = await store.TryGetCashAsync(tenant);
        if (!read) throw new PlatformUnavailableException("The account's cash could not be read; try again in a moment.");
        var customer = cash?.CustomerRef ?? throw new InvalidPayloadException("This account has bought no cash yet, so the portal has nothing to show: start-top-up opens its first payment.");
        answers.PutPlain(request.Id, new JsonObject
        {
            ["url"] = await payments.OpenPortalAsync(customer, BillPage(tenant)),
            ["note"] = "Give the person this link: it opens their invoices and saved card, for a few minutes. Anyone who holds it can see them, so keep it to the person."
        });
    }

    private string BillPage(string tenant) => $"{settings.SiteUrl.TrimEnd('/')}/accounts/{Uri.EscapeDataString(tenant)}/bill";

    private string Money(long millionths) => $"{menu.Currency} {millionths / 1_000_000m:0.00}";

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
