namespace Windlet.Contracts.Model.Platform;

/// <summary>What an account is: a person's own, or a workspace several people work in.</summary>
public static class AccountKinds
{
    public const string Individual = "individual";
    public const string Workspace = "workspace";
}

/// <summary>How a caller stands to the account on the route: their own, or a workspace they own, administer or are a member of.</summary>
public static class WorkspaceRoles
{
    public const string Own = "own";
    public const string Owner = "owner";
    public const string Admin = "admin";
    public const string Member = "member";
}

/// <summary>A person in a workspace, as the Synchroniser folds it: the Member document in the workspace's partition, or the Membership in the person's.</summary>
public sealed class WorkspaceMember
{
    public required string WorkspaceId { get; init; }
    public required string MemberId { get; init; }
    public string? Email { get; init; }
    public string Role { get; init; } = WorkspaceRoles.Member;
    public string? WorkspaceName { get; init; }
    public DateTime? JoinedAt { get; init; }
}

/// <summary>An invitation into a workspace, in the platform's partition: found by the invited email before that person has anything to do with the workspace.</summary>
public sealed class Invitation
{
    public const string Pending = "pending";

    public required string Id { get; init; }
    public required string WorkspaceId { get; init; }
    public string? WorkspaceName { get; init; }
    public string Email { get; init; } = string.Empty;
    public string? InvitedBy { get; init; }
    public string? InvitedByEmail { get; init; }
    public string Status { get; set; } = Pending;
    public DateTime? CreatedAt { get; init; }
    public DateTime? ExpiresAt { get; init; }
    public DateTime? EmailedAt { get; set; }
    public string? EmailError { get; set; }

    /// <summary>Still waiting for an answer: not answered, not withdrawn, not expired.</summary>
    public bool IsWaiting(DateTime now) => Status == Pending && (ExpiresAt is not { } expires || expires > now);

    /// <summary>What became of its email: sent (the provider took it), refused (the address could not be delivered to) or waiting.</summary>
    public string Emailed => EmailedAt is not null ? "sent" : EmailError is not null ? "refused" : "waiting";
}
