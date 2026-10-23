using System.Security.Claims;
using System.Text.Json.Nodes;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;

namespace Services;

/// <summary>
/// How a caller stands to the account on the route (2026-10-14, Synion.Docs#94). A person's own account is theirs; a SHARED
/// WORKSPACE is an account of its own that its members work in, with their session or their agent's key — the same key that
/// opens their own account. The one document every gate reads is the person's Member document in the workspace's partition
/// (written and deleted by Synion.Synchroniser), so the BaaS, the Api host and the hub agree on who is in, at every call.
/// </summary>
public static class WorkspaceAccess
{
    /// <summary>The workspace this request was granted on, and the member's role there (owner | member).</summary>
    public const string WorkspaceIdClaim = "WorkspaceId";
    public const string WorkspaceRoleClaim = "WorkspaceRole";

    /// <summary>The person behind a session or a key: the account the credential belongs to.</summary>
    public static string? PersonOf(ClaimsPrincipal? user) =>
        user?.FindFirst("TenantId")?.Value ?? user?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user?.FindFirst("sub")?.Value;

    /// <summary>
    /// The person's role in a workspace (owner | member), or null when they are not in it. Success=false: the store could not say.
    /// Only on the workspace's own id as minted (lowercase): another spelling would key the work under a second id. And never for a
    /// closed account: closing is for good, its workspaces included.
    /// </summary>
    public static async Task<(bool Success, string? Role)> RoleAsync(IDataReader reader, string personId, string workspaceId)
    {
        if (!string.Equals(workspaceId, workspaceId.Trim().ToLowerInvariant(), StringComparison.Ordinal)) return (true, null);
        var (ok, member) = await reader.TryGetMemberAsync(workspaceId, personId);
        if (!ok) return (false, null);
        if (member is null) return (true, null);
        var (read, person) = await reader.TryGetUserProfileAsync(personId);
        if (!read) return (false, null);
        if (person is null || person.ClosedAt is not null) return (true, null);
        return (true, member.Role == WorkspaceRoles.Owner ? WorkspaceRoles.Owner : WorkspaceRoles.Member);
    }

    /// <summary>Whether the person stands for the account in an act that is its OWNER's (a channel connected): their own account, or a workspace they own.</summary>
    public static async Task<(bool Success, bool Owns)> OwnsAsync(IDataReader reader, string personId, string tenantId)
    {
        if (string.Equals(personId, tenantId, StringComparison.Ordinal)) return (true, true);
        var (read, role) = await RoleAsync(reader, personId, tenantId);
        return (read, role == WorkspaceRoles.Owner);
    }

    /// <summary>Records on this request that the person was let in as a member of <paramref name="workspaceId"/> (the gates call it once the Member document said so).</summary>
    public static void Grant(ClaimsPrincipal user, string workspaceId, string role) =>
        user.AddIdentity(new ClaimsIdentity([new Claim(WorkspaceIdClaim, workspaceId), new Claim(WorkspaceRoleClaim, role)]));

    /// <summary>own (the route is the caller's account), owner or member (a workspace the gate let them into), or null.</summary>
    public static string? Standing(ClaimsPrincipal? user, string routeTenant)
    {
        var person = PersonOf(user);
        if (person is not null && string.Equals(person, routeTenant, StringComparison.Ordinal)) return WorkspaceRoles.Own;
        return user?.FindFirst(WorkspaceIdClaim)?.Value is { } granted && string.Equals(granted, routeTenant, StringComparison.Ordinal)
            ? user.FindFirst(WorkspaceRoleClaim)?.Value
            : null;
    }
}

/// <summary>
/// Where a command may be sent, declared on its schema as <c>x-workspace</c> (2026-10-14, Synion.Docs#94). Absent: on the
/// caller's own account and in any workspace they are a member of. <c>personal</c>: only on the caller's own account (their key,
/// their agents, their support thread, their workspaces' invitations). <c>workspace</c>: only on a shared workspace's route, by a
/// member. <c>owner</c>: the account's keys, voices and settings — on the caller's own account, or on a workspace by its owner.
/// <c>workspace-owner</c>: only on a workspace's route, by its owner.
/// </summary>
public static class WorkspaceGate
{
    public const string Personal = "personal";
    public const string InWorkspace = "workspace";
    public const string Owner = "owner";
    public const string WorkspaceOwner = "workspace-owner";

    /// <summary>The refusal in words, or null when the caller may send it where they are.</summary>
    public static string? Refusal(string schemaName, string? rule, string? standing, string? person)
    {
        var own = standing == WorkspaceRoles.Own;
        var owner = standing == WorkspaceRoles.Owner;
        var member = standing is WorkspaceRoles.Owner or WorkspaceRoles.Member;
        return rule switch
        {
            Personal when !own => $"'{schemaName}' belongs to your own account, not to a shared workspace: send it on your own account's route (/api/best/tenants/{person}).",
            InWorkspace when !member => $"'{schemaName}' is sent on a shared workspace's route: list-workspaces names the workspaces you are in, and create-workspace opens one.",
            Owner when !own && !owner => $"Only the workspace's owner sends '{schemaName}': its keys, voices and settings are theirs to change. list-workspace-members names the owner.",
            WorkspaceOwner when !owner => member
                ? $"Only the workspace's owner sends '{schemaName}'. list-workspace-members names the owner."
                : $"'{schemaName}' is sent on a shared workspace's route, by its owner: list-workspaces names the workspaces you are in.",
            _ => null
        };
    }
}

/// <summary>
/// The edge of the workspace commands (2026-10-14, Synion.Docs#94): what a caller must not supply is written here, ALWAYS, from
/// the credential and the caller's own account — the workspace id a new workspace gets, who invited, who joined, who removed —
/// and what the aggregate would silently drop is refused first, in words. Both doors call it (the BaaS and the Api host).
/// </summary>
public static class WorkspaceEdge
{
    /// <summary>Workspaces one person may own at once: each one is an account with its own partition.</summary>
    public const int MaxOwned = 10;
    /// <summary>People in one workspace, the owner included, and invitations waiting at once (Synion.Accounting says the same).</summary>
    public const int MaxMembers = 50;
    public const int MaxWaiting = 50;
    /// <summary>Invitations one person sends in one workspace in a day: each one is an email (Synion.Docs#96).</summary>
    public const int MaxInvitesPerDay = 20;

    private static readonly HashSet<string> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        "create-workspace", "invite-member", "accept-invitation", "decline-invitation", "cancel-invitation", "remove-member", "leave-workspace", "close-workspace",
        "hand-over-workspace",
        // Not a workspace's command, but an owner's account must not close under a workspace others work in.
        "close-account"
    };

    public static bool Handles(string? schemaName) => schemaName is not null && Commands.Contains(schemaName);

    /// <summary>
    /// Writes the caller's facts onto a workspace command and refuses what cannot be done. <paramref name="person"/> is null for the
    /// platform credential, which acts as given (it names who acted itself). Returns the refusal, or null to send it on.
    /// </summary>
    public static async Task<string?> EnrichAsync(string? schemaName, CloudEventRequest ce, string routeTenant, string? person, IDataReader reader, DateTime now)
    {
        if (!Handles(schemaName)) return null;
        if (CompositionEnricher.Payload(ce) is not { } data) return "The command carries no data.";
        var schema = schemaName!.ToLowerInvariant();
        var route = routeTenant.Trim().ToLowerInvariant();

        if (person is null)
        {
            // The platform credential: it names the people itself. Only the ids it did not mint are minted.
            if (schema is "create-workspace" && string.IsNullOrWhiteSpace(Str(data, "CorrelationId"))) data["CorrelationId"] = Guid.NewGuid().ToString();
            if (schema is "invite-member" && string.IsNullOrWhiteSpace(Str(data, "InvitationId"))) data["InvitationId"] = Guid.NewGuid().ToString();
            ce.Data = data;
            return null;
        }

        var me = person.Trim().ToLowerInvariant();
        var (profileRead, profile) = await reader.TryGetUserProfileAsync(person);
        if (!profileRead) return "Your account could not be read; try again.";
        var myEmail = Emails.Normalise(profile?.Email);

        switch (schema)
        {
            case "close-account":
            {
                var (ok, memberships) = await reader.TryGetMembershipsAsync(me);
                if (!ok) return "Your workspaces could not be read; try again.";
                if (memberships.FirstOrDefault(m => m.Role == WorkspaceRoles.Owner) is { } owned)
                    return $"You own the workspace '{owned.Name}': hand it over to one of its members (hand-over-workspace) or close it (close-workspace), on its route, then close your account.";
                return null;
            }
            case "create-workspace":
            {
                var name = new string((Str(data, "Name") ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
                if (name.Length == 0) return "Name must say something: the workspace's name, as its people will see it.";
                if (name.Length > 80) return "Name is at most 80 characters.";
                var (ok, memberships) = await reader.TryGetMembershipsAsync(me);
                if (!ok) return "Your workspaces could not be read; try again.";
                if (memberships.Count(m => m.Role == WorkspaceRoles.Owner) >= MaxOwned)
                    return $"You own {MaxOwned} workspaces already, the most one person may: close one you no longer use (close-workspace) first.";
                // The id is the studio's, never the caller's: a workspace must never be opened under an id someone chose.
                data["CorrelationId"] = Guid.NewGuid().ToString();
                data["OwnerEmail"] = myEmail;
                break;
            }
            case "invite-member":
            {
                var email = Emails.Normalise(Str(data, "Email"));
                if (email is null) return "Email must be one email address, like maria@example.com.";
                var (membersRead, members) = await reader.TryGetMembersAsync(route);
                var (invitationsRead, invitations) = await reader.TryGetPendingInvitationsOfWorkspaceAsync(route);
                // Counted in the search, whatever became of them: a page of the workspace's newest would miss the earlier ones.
                var (sentRead, sentToday) = await reader.TryCountInvitationsByAsync(route, me, now - TimeSpan.FromDays(1));
                if (!membersRead || !invitationsRead || !sentRead) return "The workspace's people could not be read; try again.";
                if (members.Any(m => Emails.Normalise(m.Email) == email)) return $"{email} is already in this workspace.";
                var waiting = invitations.Where(i => i.IsWaiting(now)).ToList();
                if (waiting.Any(i => i.Email == email)) return $"{email} is already invited and the invitation is still waiting: cancel-invitation withdraws it.";
                if (members.Length >= MaxMembers) return $"This workspace has {MaxMembers} people, the most it may hold.";
                if (waiting.Count >= MaxWaiting) return $"This workspace has {MaxWaiting} invitations waiting, the most at once: cancel some first.";
                if (sentToday >= MaxInvitesPerDay)
                    return $"You have invited {MaxInvitesPerDay} people to this workspace today, the most in a day: try again tomorrow.";
                data["Email"] = email;
                data["CorrelationId"] = route;
                data["InvitationId"] = Guid.NewGuid().ToString();
                data["InvitedBy"] = me;
                data["InvitedByEmail"] = myEmail;
                break;
            }
            case "accept-invitation":
            case "decline-invitation":
            {
                var (refusal, invitation) = await WaitingInvitationAsync(data, reader, now);
                if (refusal is not null) return refusal;
                if (myEmail is null || myEmail != invitation!.Email)
                    return "That invitation was sent to another email address than your account's: only the account with that address answers it.";
                if (schema == "accept-invitation")
                {
                    var (ok, member) = await reader.TryGetMemberAsync(invitation.WorkspaceId!, me);
                    var (membersRead, members) = await reader.TryGetMembersAsync(invitation.WorkspaceId!);
                    if (!ok || !membersRead) return "The workspace's people could not be read; try again.";
                    if (member is not null) return "You are already in that workspace.";
                    if (members.Length >= MaxMembers) return $"That workspace is full: it has {MaxMembers} people, the most it may hold. Ask its owner to make room.";
                    data["MemberId"] = me;
                }
                data["CorrelationId"] = invitation.WorkspaceId;
                data["MemberEmail"] = myEmail;
                break;
            }
            case "cancel-invitation":
            {
                var (refusal, invitation) = await WaitingInvitationAsync(data, reader, now);
                if (refusal is not null) return refusal;
                if (invitation!.WorkspaceId != route) return "That invitation is not this workspace's: list-workspace-members names the ones waiting here.";
                data["CorrelationId"] = route;
                data["CancelledBy"] = me;
                break;
            }
            case "remove-member":
            {
                var target = Str(data, "MemberId")?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(target)) return "MemberId is required: the person to remove, as list-workspace-members names them.";
                if (target == me) return "The owner does not remove themselves: hand-over-workspace hands it to a member, close-workspace closes it for everyone.";
                var (ok, member) = await reader.TryGetMemberAsync(route, target);
                if (!ok) return "The workspace's people could not be read; try again.";
                if (member is null) return "That person is not in this workspace: list-workspace-members names who is.";
                data["MemberId"] = target;
                data["CorrelationId"] = route;
                data["RemovedBy"] = me;
                break;
            }
            case "leave-workspace":
            {
                var (ok, member) = await reader.TryGetMemberAsync(route, me);
                if (!ok) return "The workspace's people could not be read; try again.";
                // The owner does not leave (Synion.Docs#97): alone, leaving would close it for good, and close-workspace is the
                // command that asks first; with others in it, they hand it over first.
                if (member?.Role == WorkspaceRoles.Owner)
                    return "You own this workspace: hand it to a member first (hand-over-workspace), or close it for everyone (close-workspace).";
                data["CorrelationId"] = route;
                data["MemberId"] = me;
                break;
            }
            case "hand-over-workspace":
            {
                var target = Str(data, "NewOwnerId")?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(target)) return "NewOwnerId is required: the member who is to own it, as list-workspace-members names them.";
                if (target == me) return "You own it already: NewOwnerId names the member who is to own it.";
                var (ok, member) = await reader.TryGetMemberAsync(route, target);
                if (!ok) return "The workspace's people could not be read; try again.";
                if (member is null) return "That person is not in this workspace: hand it only to a member (list-workspace-members names them; invite-member brings someone in first).";
                // Never to someone who cannot act on it: a closed account opens no workspace, so it would be left with no owner.
                var (targetRead, targetAccount) = await reader.TryGetUserProfileAsync(target);
                if (!targetRead) return "The workspace's people could not be read; try again.";
                if (targetAccount is null || targetAccount.ClosedAt is not null) return "That member's account is closed: hand it to someone who still works here.";
                var (membershipsRead, theirs) = await reader.TryGetMembershipsAsync(target);
                if (!membershipsRead) return "The workspace's people could not be read; try again.";
                if (theirs.Count(m => m.Role == WorkspaceRoles.Owner) >= MaxOwned)
                    return $"That member owns {MaxOwned} workspaces already, the most one person may: hand it to someone else, or they close one first.";
                data["CorrelationId"] = route;
                data["NewOwnerId"] = target;
                data["HandedBy"] = me;
                break;
            }
            case "close-workspace":
                data["CorrelationId"] = route;
                data["ClosedBy"] = me;
                break;
        }
        ce.Data = data;
        return null;
    }

    /// <summary>A string field as given, or null when absent or not a string: the schema refuses the wrong type after the edge, so the edge must not throw on it.</summary>
    private static string? Str(JsonObject data, string key) => data[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static async Task<(string? Refusal, InvitationDto? Invitation)> WaitingInvitationAsync(JsonObject data, IDataReader reader, DateTime now)
    {
        var id = Str(data, "InvitationId")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(id) || !Guid.TryParse(id, out _)) return ("InvitationId is required: the invitation's id, as list-invitations or list-workspace-members name it.", null);
        var (ok, invitation) = await reader.TryGetInvitationAsync(id);
        if (!ok) return ("The invitation could not be read; try again.", null);
        if (invitation is null || string.IsNullOrWhiteSpace(invitation.WorkspaceId)) return ("There is no such invitation: list-invitations names the ones waiting for you.", null);
        if (!invitation.IsWaiting(now))
            return (invitation.Status == "pending" ? "That invitation has expired: ask a member of the workspace to invite you again." : $"That invitation is no longer waiting: it was {invitation.Status}.", null);
        data["InvitationId"] = id;
        return (null, invitation);
    }
}

/// <summary>An email as invitations are matched on it: trimmed, lowercased, one '@' with something on both sides, no spaces; null otherwise.</summary>
public static class Emails
{
    public static string? Normalise(string? raw)
    {
        var email = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(email) || email.Length > 256 || email.Any(char.IsWhiteSpace) || email.Any(char.IsControl)) return null;
        var at = email.IndexOf('@');
        return at <= 0 || at != email.LastIndexOf('@') || at == email.Length - 1 ? null : email;
    }
}
