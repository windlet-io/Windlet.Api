namespace Contracts.Model.Accounting;

/// <summary>
/// One change a person made in an account (DocType Change, id change:{requestId}, in the account's partition; Synion.Docs#98):
/// who sent which command, when, on which project and production. The sender is an id and a kind, never a name or an email:
/// the reader turns it into one.
/// </summary>
public class ChangeDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = string.Empty;
    public string? TenantId { get; set; }
    public DateTime? CreatedAt { get; set; }
    /// <summary>A person's id (their own account's) or an administrator's.</summary>
    public string? SenderId { get; set; }
    /// <summary>page (their session: the pages and the director) | agent (their agent's key) | admin (Synion support).</summary>
    public string? SenderKind { get; set; }
    /// <summary>The stream the command changed: the correlationId it was answered with (Synion.Docs#100).</summary>
    public string? CorrelationId { get; set; }
    public string? CommandType { get; set; }
    public string? EventType { get; set; }
    public string? ProjectId { get; set; }
    public string? ProductionId { get; set; }
}
