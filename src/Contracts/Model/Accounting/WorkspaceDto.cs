namespace Contracts.Model.Accounting;

// Shared workspaces (2026-10-14, Synion.Docs#94): the documents Synion.Synchroniser writes for a workspace's people. A workspace
// is an account of its own: its keys and settings are on its UserProfile (Kind "workspace"), its people are these.

/// <summary>The roles in a workspace, and how a caller stands to the account on the route.</summary>
public static class WorkspaceRoles
{
    public const string Owner = "owner";
    public const string Member = "member";
    /// <summary>Not a workspace role: the route is the caller's OWN account.</summary>
    public const string Own = "own";
}

/// <summary>One person in a workspace (DocType Member, id member:{personId}, in the WORKSPACE's partition): what every gate reads.</summary>
public class MemberDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = string.Empty;
    public string? WorkspaceId { get; set; }
    public string? MemberId { get; set; }
    public string? Email { get; set; }
    public string? Role { get; set; }
    /// <summary>The workspace's name when they joined.</summary>
    public string? Name { get; set; }
    public DateTime? CreatedAt { get; set; }
}

/// <summary>A workspace a person belongs to (DocType Membership, id membership:{workspaceId}, in the PERSON's partition).</summary>
public class MembershipDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = string.Empty;
    public string? WorkspaceId { get; set; }
    public string? Role { get; set; }
    public string? Name { get; set; }
    public DateTime? CreatedAt { get; set; }
}

/// <summary>An invitation (DocType Invitation, id = the invitation id, in the PLATFORM's partition): found by the invited email or its workspace.</summary>
public class InvitationDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = string.Empty;
    public string? WorkspaceId { get; set; }
    /// <summary>The workspace's name when the invitation was made.</summary>
    public string? Name { get; set; }
    public string? Email { get; set; }
    public string? InvitedBy { get; set; }
    public string? InvitedByEmail { get; set; }
    /// <summary>Who sent the invitation (Synion.Docs#98): its email names them, even one sent again at an alignment.</summary>
    public string? SenderId { get; set; }
    public string? SenderKind { get; set; }
    /// <summary>pending | accepted | declined | cancelled | closed — expired is derived: <see cref="IsWaiting"/>.</summary>
    public string? Status { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    /// <summary>When its email was accepted by the mail provider (Synion.Docs#96); null until then.</summary>
    public DateTime? EmailedAt { get; set; }
    /// <summary>Why its email was refused for good (the provider's status only); null otherwise.</summary>
    public string? EmailError { get; set; }

    /// <summary>Still to be answered: pending and not past its expiry at <paramref name="now"/>.</summary>
    public bool IsWaiting(DateTime now) => Status == "pending" && ExpiresAt is { } at && at > now;
}
