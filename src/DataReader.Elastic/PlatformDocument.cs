namespace Windlet.DataReader.Elastic;

/// <summary>
/// What this reader reads of Windlet.Synchroniser's one flat document (its <c>PlatformDoc</c>): the fields of an Account and of
/// a Registration, camelCase in the index as the client maps them. A field another entity does not use stays null.
/// </summary>
internal sealed class PlatformDocument
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = string.Empty;
    public string? Partition { get; set; }
    public string? TenantId { get; set; }

    public string? Status { get; set; }
    public DateTime? Applies { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public string? Email { get; set; }

    public string? KeyHash { get; set; }
    public string? KeyLabel { get; set; }
    public DateTime? KeyCreatedAt { get; set; }
    public DateTime? ClosedAt { get; set; }

    public string? UserCode { get; set; }
    public string? AgentLabel { get; set; }
    public string? Connection { get; set; }
    public string? CredentialLifetime { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? DeniedAt { get; set; }
    public DateTime? ClaimedAt { get; set; }
}

internal static class DocTypes
{
    public const string Account = "Account";
    public const string Registration = "Registration";
}
