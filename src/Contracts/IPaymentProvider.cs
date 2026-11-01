using Windlet.Contracts.Model.Platform;

namespace Windlet.Contracts;

/// <summary>What a top-up opens: the provider's customer, what the cash costs before tax, in cents, and the pages it comes back to. The key makes a retry open the same page.</summary>
public sealed record TopUpRequest(string IdempotencyKey, string Tenant, string CustomerRef, long AmountCents, string Currency, string? RegistrationNumber, string By, string SuccessUrl, string CancelUrl);

/// <summary>A payment page opened: what the payment is known by from here on, where the person pays, and until when.</summary>
public sealed record OpenedTopUp(string PaymentRef, string Url, DateTime? ExpiresAt);

/// <summary>A payment as the provider holds it: what it is known by, whose it is, and what it came to before and after tax, in cents.</summary>
public sealed record PaymentSplit(string PaymentRef, string Tenant, long SubtotalCents, long TotalCents);

/// <summary>A notification whose signature holds, in the platform's terms. Id is the provider's own, the same on a redelivery.</summary>
public abstract record PaymentNotification(string Id, DateTime At);

/// <summary>A payment page was paid: the amount before tax, and whose it is by what the page was opened with.</summary>
public sealed record PaymentConfirmed(string Id, DateTime At, string? Tenant, string PaymentRef, long SubtotalCents, string Currency, string? CustomerRef, string? InvoiceRef, string? By) : PaymentNotification(Id, At);

/// <summary>Money left a charge, a refund or a dispute's withdrawal, in cents as paid, so tax included. Ref is what it is known by, Charge the provider's charge it left.</summary>
public sealed record PaymentTakenBack(string Id, DateTime At, string Ref, string Charge, long GrossCents, string Reason) : PaymentNotification(Id, At);

/// <summary>Money taken back came back: a dispute won, a refund that failed. Same Ref as the money that left.</summary>
public sealed record PaymentGivenBack(string Id, DateTime At, string Ref, string Charge, long GrossCents, string Reason) : PaymentNotification(Id, At);

/// <summary>Signed, and nothing the platform takes: named for the log.</summary>
public sealed record PaymentNotificationIgnored(string Id, DateTime At, string Kind) : PaymentNotification(Id, At);

/// <summary>A notification whose signature does not hold: nothing in it is believed.</summary>
public sealed class PaymentNotificationRefusedException(string message) : Exception(message);

/// <summary>Why the provider would not do what it was asked: said in the edge's words, its own code stays in the log.</summary>
public enum PaymentFailure
{
    /// <summary>The provider did not answer or refused for a reason that is not the caller's to fix.</summary>
    Unavailable,
    /// <summary>The billing identity's address does not say where the customer is, for tax.</summary>
    TaxLocation,
    /// <summary>The same command id came with something else.</summary>
    ReusedId
}

public sealed class PaymentProviderException(PaymentFailure failure, string code) : Exception(code)
{
    public PaymentFailure Failure { get; } = failure;
}

/// <summary>
/// The payment provider as the edge knows it (spec#203): who to invoice, a page to pay on, a portal, and what its notifications say. Its adapter is the only
/// code that names it; a refund is Windlet.Accounting's, through its own seam, on its own key.
/// </summary>
public interface IPaymentProvider
{
    /// <summary>The header a notification's signature comes in.</summary>
    string SignatureHeader { get; }

    /// <summary>The account's one customer, created if it has none, holding the billing identity as it stands. Its reference.</summary>
    Task<string> SaveCustomerAsync(string tenant, string? knownRef, BillingIdentity identity);

    /// <summary>The account's customer when it has one.</summary>
    Task<string?> FindCustomerAsync(string tenant);

    Task<OpenedTopUp> OpenTopUpAsync(TopUpRequest request);

    /// <summary>A link to the customer's invoices and saved card.</summary>
    Task<string> OpenPortalAsync(string customerRef, string returnUrl);

    /// <summary>What a notification says, once its signature holds. Throws <see cref="PaymentNotificationRefusedException"/> when it does not, and it holds nothing else.</summary>
    PaymentNotification ReadNotification(string body, string? signature);

    /// <summary>The payment a charge belongs to, or null when it is none of a top-up's.</summary>
    Task<PaymentSplit?> FindPaymentAsync(string charge);
}
