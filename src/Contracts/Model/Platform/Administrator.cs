namespace Windlet.Contracts.Model.Platform;

/// <summary>
/// An administrator's agent asking for an admin key (RFC 8628, the admin device flow): opened at the admin device endpoint,
/// approved or denied by an administrator in person with the code the agent showed them, claimed once at the token endpoint.
/// It names no account; once approved it names the administrator the key will be issued to, and it never carries a key.
/// </summary>
public sealed class AdminRegistration
{
    public required string Id { get; init; }
    public string Status { get; set; } = RegistrationStatus.Pending;
    public required string UserCode { get; init; }
    public required string AgentLabel { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime ExpiresAt { get; init; }
    /// <summary>The administrator who decided (their Hanko subject): set on approval or denial.</summary>
    public string? AdminId { get; set; }
    /// <summary>The approving administrator's email, as their credential gave it.</summary>
    public string? Email { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? DeniedAt { get; set; }
    public DateTime? ClaimedAt { get; set; }

    public string EffectiveStatus(DateTime nowUtc) =>
        string.Equals(Status, RegistrationStatus.Pending, StringComparison.OrdinalIgnoreCase) && nowUtc >= ExpiresAt
            ? RegistrationStatus.Expired
            : Status.ToLowerInvariant();
}

/// <summary>
/// An administrator and the one agent key they hold, by their id (their Hanko subject). Who is an administrator is the
/// administrators' Hanko project, never this record: one is made when a person of that project approves their agent.
/// </summary>
public sealed class Administrator
{
    public required string Id { get; init; }
    public string? Email { get; set; }
    /// <summary>SHA-256 hex of the current key. NEVER served. Null = no key.</summary>
    public string? KeyHash { get; set; }
    public string KeyLabel { get; set; } = string.Empty;
    public DateTime? KeyCreatedAt { get; set; }

    public bool OpensWith(string keyHash) =>
        KeyHash is { Length: > 0 } current && string.Equals(current, keyHash, StringComparison.Ordinal);
}
