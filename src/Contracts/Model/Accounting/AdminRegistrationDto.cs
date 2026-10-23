namespace Contracts.Model.Accounting;

/// <summary>
/// An administrator's agent asking for an admin key (Synion.Docs#93, slice 3): the platform partition's AdminRegistration
/// document, the same life as a person's agent's <see cref="RegistrationDto"/>. The user code is on it for the edge to check
/// a decision against; it is never served to the admin site's list.
/// </summary>
public class AdminRegistrationDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "AdminRegistration";
    public string Status { get; set; } = RegistrationStatus.Pending;
    public string UserCode { get; set; } = string.Empty;
    public string AgentLabel { get; set; } = string.Empty;
    public DateTime ExpiresAt { get; set; }
    /// <summary>The administrator who decided it (approved or denied); their email as the approval recorded it.</summary>
    public string? AdminId { get; set; }
    public string? Email { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? DeniedAt { get; set; }
    public DateTime? ClaimedAt { get; set; }

    public string EffectiveStatus(DateTime nowUtc) =>
        string.Equals(Status, RegistrationStatus.Pending, StringComparison.OrdinalIgnoreCase) && nowUtc >= ExpiresAt
            ? RegistrationStatus.Expired
            : Status.ToLowerInvariant();
}

/// <summary>An administrator and the key they hold (the platform partition's Administrator document): the hash, never the key.</summary>
public class AdministratorDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "Administrator";
    public string? AdminId { get; set; }
    public string? Email { get; set; }
    public string? Hash { get; set; }
    public string ApiKeyLabel { get; set; } = string.Empty;
    public DateTime? ApiKeyGeneratedAt { get; set; }
    public bool HasKey => !string.IsNullOrWhiteSpace(Hash);

    /// <summary>True when this administrator holds exactly that key: a revoked or replaced one opens nothing.</summary>
    public bool OpensWith(string apiKeyHash) =>
        Hash is { Length: > 0 } current && string.Equals(current, apiKeyHash, StringComparison.Ordinal);
}
