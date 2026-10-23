namespace Contracts.Model.Accounting;

/// <summary>The reserved anonymous tenant whose surface carries the onboarding catalogue. Not a
/// Hanko user id by construction (user ids are UUIDs).</summary>
public static class PublicTenant
{
    public const string Id = "public";
}

/// <summary>A registration's lifecycle. Forward only; <c>expired</c> is DERIVED at read time.</summary>
public static class RegistrationStatus
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Denied = "denied";
    public const string Claimed = "claimed";
    public const string Expired = "expired";
}

/// <summary>
/// The registration read model (docType Registration) — one document per agent self-onboarding
/// attempt, in the single NON-partitioned registrations index (a pending registration belongs to
/// nobody yet). Projected by the Accounting component's Registering aggregate. Never carries a key.
/// </summary>
public class RegistrationDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "Registration";
    /// <summary>pending | approved | denied | claimed (stored). Use <see cref="EffectiveStatus"/>.</summary>
    public string Status { get; set; } = RegistrationStatus.Pending;
    public string UserCode { get; set; } = string.Empty;
    public string AgentLabel { get; set; } = string.Empty;
    public string? Email { get; set; }
    public DateTime ExpiresAt { get; set; }
    /// <summary>Set from approval on — the account the key will be issued for.</summary>
    public string? TenantId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? DeniedAt { get; set; }
    public DateTime? ClaimedAt { get; set; }

    /// <summary>A still-pending registration past its TTL is expired — derived, never stored.</summary>
    public string EffectiveStatus(DateTime nowUtc) =>
        string.Equals(Status, RegistrationStatus.Pending, StringComparison.OrdinalIgnoreCase) && nowUtc >= ExpiresAt
            ? RegistrationStatus.Expired
            : Status.ToLowerInvariant();
}
