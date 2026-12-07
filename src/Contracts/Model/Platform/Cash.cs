namespace Windlet.Contracts.Model.Platform;

/// <summary>What an account holds (Windlet.Ui#96), in whole millionths of the menu's currency, when a fact last changed it, and the provider's customer from its last purchase, never served. An account that never held any has none.</summary>
public sealed record AccountCash(long Balance, DateTime? ChangedAt, string? CustomerRef = null);

/// <summary>
/// One fact of an account's cash: its type as the stream tells it, what it is for (the id it is taken once by), its amount, what it
/// left the balance at, why, when, and <paramref name="Key"/>, the place get-cash-history pages by; the payment a reversal reverses and who
/// started a purchase, and who sent it, which only an administrator reads (get-account-cash).
/// </summary>
public sealed record CashFact(string Type, string Ref, long Amount, long Balance, string? Reason, DateTime At, string Key, string? PaymentRef = null, string? BoughtBy = null, string? SenderId = null, string? SenderKind = null);

/// <summary>The legal entity an account's invoices name (Windlet.Ui#96), as Windlet.Accounting normalised it: the country upper case, the email lower case.</summary>
public sealed record BillingIdentity(string LegalName, string? RegistrationNumber, IReadOnlyList<string> AddressLines, string Country, string BillingEmail, DateTime? SetAt, string? PostalCode = null, string? State = null)
{
    public bool Same(BillingIdentity? other) =>
        other is not null && LegalName == other.LegalName && RegistrationNumber == other.RegistrationNumber
        && AddressLines.SequenceEqual(other.AddressLines) && Country == other.Country && BillingEmail == other.BillingEmail
        && PostalCode == other.PostalCode && State == other.State;
}

/// <summary>The fact types of an account's cash, as the stream and get-cash-history name them.</summary>
public static class CashFactTypes
{
    public const string Granted = "CashGranted";
    public const string Bought = "CashBought";
    public const string TakenBack = "CashTakenBack";
    public const string Restored = "CashRestored";
    public const string Drawn = "CashDrawn";
}
