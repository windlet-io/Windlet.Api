using System.Collections.Concurrent;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Tests;

/// <summary>The payment provider behind its seam: what it was asked, a customer per tenant, a page per key. A notification opens with its one signature, and says what the test queued under its body.</summary>
public sealed class FakePayments : IPaymentProvider
{
    public const string Signature = "signed";
    public string SignatureHeader => "X-Test-Signature";

    public ConcurrentDictionary<string, BillingIdentity> Customers { get; } = new();
    public ConcurrentQueue<TopUpRequest> TopUps { get; } = new();
    public ConcurrentQueue<string> Portals { get; } = new();
    public ConcurrentDictionary<string, PaymentNotification> Notifications { get; } = new();
    public ConcurrentDictionary<string, PaymentSplit> Payments { get; } = new();
    /// <summary>What the next ask fails with.</summary>
    public PaymentFailure? Failing { get; set; }

    private void Answering()
    {
        if (Failing is { } failure) throw new PaymentProviderException(failure, "test");
    }

    public Task<string> SaveCustomerAsync(string tenant, string? knownRef, BillingIdentity identity)
    {
        Answering();
        Customers[tenant] = identity;
        return Task.FromResult(knownRef ?? $"cus_{tenant}");
    }

    public Task<string?> FindCustomerAsync(string tenant)
    {
        Answering();
        return Task.FromResult(Customers.ContainsKey(tenant) ? $"cus_{tenant}" : null);
    }

    public Task<OpenedTopUp> OpenTopUpAsync(TopUpRequest request)
    {
        Answering();
        TopUps.Enqueue(request);
        var paymentRef = $"pay_{Math.Abs(request.IdempotencyKey.GetHashCode()):x}";
        return Task.FromResult(new OpenedTopUp(paymentRef, $"https://pay.test/{paymentRef}", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
    }

    public Task<string> OpenPortalAsync(string customerRef, string returnUrl)
    {
        Answering();
        Portals.Enqueue($"{customerRef} {returnUrl}");
        return Task.FromResult($"https://portal.test/{customerRef}");
    }

    public PaymentNotification ReadNotification(string body, string? signature)
    {
        if (signature != Signature) throw new PaymentNotificationRefusedException("bad signature");
        return Notifications[body];
    }

    public Task<PaymentSplit?> FindPaymentAsync(string charge)
    {
        Answering();
        return Task.FromResult(Payments.TryGetValue(charge, out var split) ? split : null);
    }
}
