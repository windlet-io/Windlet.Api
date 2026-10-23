namespace Windlet.Contracts.Model.Platform;

/// <summary>A registration's lifecycle. Forward only; <c>expired</c> is derived at read time.</summary>
public static class RegistrationStatus
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Denied = "denied";
    public const string Claimed = "claimed";
    public const string Expired = "expired";
}

/// <summary>
/// One agent registration (RFC 8628): opened at the device endpoint, approved or denied by a person on the activation page
/// with the code the agent showed them, claimed once at the token endpoint. It belongs to nobody until approved, and never
/// carries a key.
/// </summary>
public sealed class Registration
{
    public required string Id { get; init; }
    public string Status { get; set; } = RegistrationStatus.Pending;
    public required string UserCode { get; init; }
    public required string AgentLabel { get; init; }
    /// <summary>The connection's name the agent sent (BEST 0.9.17), given back as the token answer's <c>name</c>; null when it sent none.</summary>
    public string? Connection { get; init; }
    public string CredentialLifetime { get; init; } = "durable";
    public DateTime CreatedAt { get; init; }
    public DateTime ExpiresAt { get; init; }
    /// <summary>The account the key will be issued for: set on approval.</summary>
    public string? TenantId { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? DeniedAt { get; set; }
    public DateTime? ClaimedAt { get; set; }

    public string EffectiveStatus(DateTime nowUtc) =>
        string.Equals(Status, RegistrationStatus.Pending, StringComparison.OrdinalIgnoreCase) && nowUtc >= ExpiresAt
            ? RegistrationStatus.Expired
            : Status.ToLowerInvariant();
}
