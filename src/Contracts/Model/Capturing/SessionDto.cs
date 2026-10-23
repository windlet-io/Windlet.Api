namespace Contracts.Model.Capturing;

/// <summary>
/// A held session (docType Session), one document per session (id = the agent-minted CorrelationId) in
/// {tenantId}-{SessionsIndex}. Written by Synion.Capturer; state and deadlines only — the session itself lives
/// encrypted in the Capturer's vault and is never read by this API.
/// </summary>
public class SessionDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "Session";
    public string TenantId { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    public string Origin { get; set; } = string.Empty;
    /// <summary>pending | ready | dropped | expired (stored: the site signed it out, <see cref="SignedOutAt"/>); expired is also derived at read time.</summary>
    public string Status { get; set; } = "pending";
    /// <summary>The human's WebSocket room link, present while pending; served only while the room is open.</summary>
    public string? RoomUrl { get; set; }
    public DateTime RequestedAt { get; set; }
    public DateTime RoomExpiresAt { get; set; }
    public DateTime? ReadyAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? DroppedAt { get; set; }
    /// <summary>When a walk found the site had signed the session out (Sudio.Docs#123).</summary>
    public DateTime? SignedOutAt { get; set; }

    /// <summary>What the caller sees: a pending room past its deadline, or a ready session past its expiry, is expired.</summary>
    public string EffectiveStatus(DateTime nowUtc) => Status switch
    {
        "pending" when nowUtc >= RoomExpiresAt => "expired",
        "ready" when ExpiresAt is { } exp && nowUtc >= exp => "expired",
        _ => Status
    };
}
