using System.Security.Claims;
using System.Text.Json.Nodes;
using CloudEventData;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Contracts.Security;

namespace Windlet.Services;

/// <summary>
/// How a caller stands to the account on the route (Windlet.Ui#93, Sudio's pattern). A person's own account is theirs; a WORKSPACE is an
/// account of its own that its members work in, with their session or their agent's key: the same key that opens their own account.
/// The one document every gate reads is the person's Member document in the workspace's partition, which Windlet.Synchroniser writes
/// and deletes, so the doors, the registry and the event stream agree on who is in, at every call. A workspace whose own account
/// reads closed opens for nobody, from when close-workspace is answered and before its people's documents go.
/// </summary>
public static class WorkspaceAccess
{
    /// <summary>The workspace this request was granted on, and the member's role there (owner | admin | member).</summary>
    public const string WorkspaceIdClaim = "WorkspaceId";
    public const string WorkspaceRoleClaim = "WorkspaceRole";

    /// <summary>
    /// The person's role in a workspace, or null when they are not in it. Success=false: the store could not say. Only on the
    /// workspace's own id as minted (lower case): another spelling would key the work under a second id. Never for a closed account.
    /// </summary>
    public static async Task<(bool Success, string? Role)> RoleAsync(IDataReader reader, string personId, string workspaceId)
    {
        if (!string.Equals(workspaceId, workspaceId.Trim().ToLowerInvariant(), StringComparison.Ordinal)) return (true, null);
        var (ok, member) = await reader.TryGetMemberAsync(workspaceId, personId.Trim().ToLowerInvariant());
        if (!ok) return (false, null);
        if (member is null) return (true, null);
        var (read, person) = await reader.TryGetAccountAsync(personId);
        if (!read) return (false, null);
        if (person is null || person.ClosedAt is not null) return (true, null);
        // close-workspace is answered once the workspace's account reads closed, a moment before its people's documents go.
        var (workspaceRead, workspace) = await reader.TryGetAccountAsync(workspaceId);
        if (!workspaceRead) return (false, null);
        if (workspace?.ClosedAt is not null) return (true, null);
        return (true, WorkspaceSystemRoles.IsSystem(member.Role) ? member.Role : WorkspaceRoles.Member);
    }

    /// <summary>
    /// Who a person's agent key belongs to and their role in the workspace it was brought to. Person is null when the key is no
    /// person's agent key (a node's key opens its own account alone); Role is null when they are not in it.
    /// </summary>
    public static async Task<(bool Success, string? Person, string? Role)> KeyInWorkspaceAsync(IDataReader reader, string workspaceId, string keyHash)
    {
        var (found, holder) = await reader.TryFindTenantByApiKeyHashAsync(keyHash);
        if (!found) return (false, null, null);
        if (holder is null || !await reader.TryValidateApiKeyAsync(holder, keyHash)) return (true, null, null);
        var (read, role) = await RoleAsync(reader, holder, workspaceId);
        return (read, holder, role);
    }

    /// <summary>Records on this request that the person was let in as a member of <paramref name="workspaceId"/>.</summary>
    public static void Grant(ClaimsPrincipal user, string workspaceId, string role) =>
        user.AddIdentity(new ClaimsIdentity([new Claim(WorkspaceIdClaim, workspaceId), new Claim(WorkspaceRoleClaim, role)]));

    /// <summary>Whether this request was already let in on the workspace.</summary>
    public static bool Granted(ClaimsPrincipal? user, string routeTenant) =>
        user?.FindFirst(WorkspaceIdClaim)?.Value is { } granted && string.Equals(granted, routeTenant, StringComparison.Ordinal);

    /// <summary>own (the route is the caller's account), owner, admin or member (a workspace the door let them into), or null.</summary>
    public static string? Standing(ClaimsPrincipal? user, string routeTenant)
    {
        if (CommandSenders.AccountOf(user) is { } person && string.Equals(person, routeTenant, StringComparison.Ordinal)) return WorkspaceRoles.Own;
        return Granted(user, routeTenant) ? user!.FindFirst(WorkspaceRoleClaim)?.Value : null;
    }
}

/// <summary>
/// Where a command may be sent, declared on its schema as <c>x-workspace</c>. Absent: on the caller's own account and in any
/// workspace they are in. <c>personal</c>: only on the caller's own account (their key, their agents, their invitations).
/// <c>workspace</c>: only on a workspace's route, by anyone in it. <c>owner</c>: the account's nodes and settings, on the caller's own
/// account or on a workspace by its owner. <c>workspace-owner</c>: only on a workspace's route, by its owner. A command may also name a key as
/// <c>x-permission</c>: the caller's own account holds every key, and on a workspace their role must (<see cref="WorkspaceSystemRoles"/>). Deny by default.
/// </summary>
public static class WorkspaceGate
{
    public const string Personal = "personal";
    public const string InWorkspace = "workspace";
    public const string Owner = "owner";
    public const string WorkspaceOwner = "workspace-owner";

    /// <summary>The refusal in words, or null when the caller may send it where they are.</summary>
    public static string? Refusal(string schemaName, string? rule, string? standing, string? person, string? permission = null)
    {
        var own = standing == WorkspaceRoles.Own;
        var owner = standing == WorkspaceRoles.Owner;
        var member = standing is WorkspaceRoles.Owner or WorkspaceRoles.Admin or WorkspaceRoles.Member;
        var whereRefused = rule switch
        {
            Personal when !own => $"'{schemaName}' belongs to your own account, not to a workspace: send it on your own account's route (/api/best/tenants/{person}).",
            InWorkspace when !member => $"'{schemaName}' is sent on a workspace's route: list-workspaces names the workspaces you are in, and create-workspace opens one.",
            Owner when !own && !owner => $"Only the workspace's owner sends '{schemaName}': its nodes and settings are theirs to change. list-workspace-members names the owner.",
            WorkspaceOwner when !owner => member
                ? $"Only the workspace's owner sends '{schemaName}'. list-workspace-members names the owner."
                : $"'{schemaName}' is sent on a workspace's route, by its owner: list-workspaces names the workspaces you are in.",
            _ => null
        };
        if (whereRefused is not null || permission is null || own) return whereRefused;
        return WorkspacePermissions.Exists(permission) && WorkspaceSystemRoles.PermissionsOf(standing).Contains(permission)
            ? null
            : $"Only the workspace's {WorkspaceSystemRoles.HoldersOf(permission)}, or their agent's key, sends '{schemaName}'. list-workspace-members names who holds which role, and the owner sets a member's role with set-member-role.";
    }

    /// <summary>The node commands a role holding NodesBringOn alone sends only for a node its holder brought on (Windlet.Ui#223).</summary>
    public static bool IsNodeCommand(string? schemaName) => schemaName?.ToLowerInvariant() is "onboard-node" or "open-node" or "close-node" or "retire-node";

    /// <summary>Whether a caller standing so must own the node they name: a workspace's role without NodesManage. Their own account, and the owner and admins, manage any.</summary>
    public static bool ManagesOnlyOwnNodes(string? standing) =>
        standing is not (null or WorkspaceRoles.Own) && !WorkspaceSystemRoles.PermissionsOf(standing).Contains(WorkspacePermissions.NodesManage);

    /// <summary>
    /// The refusal in words when <paramref name="person"/>, holding NodesBringOn alone, names a node someone else brought on, or null (Windlet.Ui#223). A node that
    /// does not exist, or for onboard-node one past onboarding, is the market edge's to refuse in its own words.
    /// </summary>
    public static string? NodeRefusal(string schemaName, string? person, NodeRecord? node)
    {
        if (node is null || person is not null && string.Equals(node.BroughtOnBy, person, StringComparison.Ordinal)) return null;
        var whose = node.BroughtOnBy is null ? "was not brought on by a member's onboard-node" : "was brought on by someone else in the workspace";
        var field = schemaName.Equals("onboard-node", StringComparison.OrdinalIgnoreCase) ? "Name" : "Node";
        return $"{field}: node {node.Name} {whose}, and a workspace's member sends '{schemaName}' only for a node they brought on (get-nodes' brought_on_by is their member_id). " +
               $"The workspace's {WorkspaceSystemRoles.HoldersOf(WorkspacePermissions.NodesManage)}, or their agent's key, sends it for any node: list-workspace-members names who holds which role." +
               (schemaName.Equals("onboard-node", StringComparison.OrdinalIgnoreCase) ? " For a machine of your own, give onboard-node another Name." : "");
    }
}

/// <summary>A workspace command the edge will not send on: in words, or because the store could not say.</summary>
public sealed record WorkspaceRefusal(string Message, bool Unavailable = false);

/// <summary>
/// The edge of the workspace commands: what a caller must not supply is written here, ALWAYS, from the credential and the caller's
/// own account (the workspace id a new workspace gets, who invited, who joined, who removed), and what the aggregate would silently
/// drop is refused first, in words.
/// </summary>
public static class WorkspaceEdge
{
    /// <summary>Workspaces one person may own at once: each one is an account with its own partition.</summary>
    public const int MaxOwned = 10;
    /// <summary>People in one workspace, the owner included, and invitations waiting at once (Windlet.Accounting says the same).</summary>
    public const int MaxMembers = 50;
    public const int MaxWaiting = 50;
    /// <summary>Invitations one person sends in one workspace in a day: each one is an email.</summary>
    public const int MaxInvitesPerDay = 20;

    private static readonly HashSet<string> Commands = new(StringComparer.OrdinalIgnoreCase)
    {
        "create-workspace", "invite-member", "accept-invitation", "decline-invitation", "cancel-invitation", "remove-member", "leave-workspace", "close-workspace", "hand-over-workspace", "set-member-role", "disconnect-directory"
    };

    public static bool Handles(string? schemaName) => schemaName is not null && Commands.Contains(schemaName);

    /// <summary>
    /// Writes the caller's facts onto a workspace command and refuses what cannot be done. <paramref name="person"/> is null for the
    /// platform credential, which acts as given and names the people itself. Returns the refusal, or null to send it on.
    /// </summary>
    public static async Task<WorkspaceRefusal?> EnrichAsync(string? schemaName, CloudEventRequest ce, string routeTenant, string? person, IDataReader reader, IMarketStore market, DateTime now)
    {
        if (!Handles(schemaName)) return null;
        if (CloudEventTenant.AsObject((object?)ce.Data) is not { } data) return new("The command carries no data.");
        var schema = schemaName!.ToLowerInvariant();
        var route = routeTenant.Trim().ToLowerInvariant();

        if (person is null)
        {
            if (schema is "create-workspace" && string.IsNullOrWhiteSpace(Str(data, "CorrelationId"))) data["CorrelationId"] = Guid.NewGuid().ToString();
            if (schema is "invite-member" && string.IsNullOrWhiteSpace(Str(data, "InvitationId"))) data["InvitationId"] = Guid.NewGuid().ToString();
            ce.Data = data;
            return null;
        }

        var me = person.Trim().ToLowerInvariant();
        var (accountRead, account) = await reader.TryGetAccountAsync(person);
        if (!accountRead) return Unreadable("Your account");
        var myEmail = Emails.Normalise(account?.Email);

        switch (schema)
        {
            case "create-workspace":
            {
                var sent = Str(data, "Name") ?? string.Empty;
                if (sent.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) return new("Name must be one line of text, with no control characters: the workspace's name, as its people will see it.");
                var name = sent.Trim();
                if (name.Length == 0) return new("Name must say something: the workspace's name, as its people will see it.");
                if (name.Length > 80) return new("Name is at most 80 characters.");
                var (ok, memberships) = await reader.TryGetMembershipsAsync(me);
                if (!ok) return Unreadable("Your workspaces");
                if (memberships.Count(m => m.Role == WorkspaceRoles.Owner) >= MaxOwned)
                    return new($"You own {MaxOwned} workspaces already, the most one person may: close one you no longer use (close-workspace) first.");
                // The id is the platform's, never the caller's: a workspace is never opened under an id someone chose.
                data["CorrelationId"] = Guid.NewGuid().ToString();
                data["Name"] = name;
                Write(data, "OwnerEmail", myEmail);
                break;
            }
            case "invite-member":
            {
                var email = Emails.Normalise(Str(data, "Email"));
                if (email is null) return new("Email must be one email address, like maria@example.com.");
                var (membersRead, members) = await reader.TryGetMembersAsync(route);
                var (invitationsRead, invitations) = await reader.TryGetPendingInvitationsOfWorkspaceAsync(route);
                // Counted in the search, whatever became of them: a page of the workspace's newest would miss the earlier ones.
                var (sentRead, sentToday) = await reader.TryCountInvitationsByAsync(route, me, now - TimeSpan.FromDays(1));
                if (!membersRead || !invitationsRead || !sentRead) return Unreadable("The workspace's people");
                if (members.Any(m => Emails.Normalise(m.Email) == email)) return new($"Email: {email} is already in this workspace.");
                var waiting = invitations.Where(i => i.IsWaiting(now)).ToList();
                if (waiting.Any(i => i.Email == email)) return new($"Email: {email} is already invited and the invitation is still waiting: cancel-invitation withdraws it.");
                if (members.Count >= MaxMembers) return new($"This workspace has {MaxMembers} people, the most it may hold: remove-member makes room.");
                if (waiting.Count >= MaxWaiting) return new($"This workspace has {MaxWaiting} invitations waiting, the most at once: cancel-invitation withdraws some.");
                if (sentToday >= MaxInvitesPerDay) return new($"You have invited {MaxInvitesPerDay} people to this workspace today, the most in a day: try again tomorrow.");
                data["Email"] = email;
                data["CorrelationId"] = route;
                data["InvitationId"] = Guid.NewGuid().ToString();
                data["InvitedBy"] = me;
                Write(data, "InvitedByEmail", myEmail);
                break;
            }
            case "accept-invitation":
            case "decline-invitation":
            {
                var (refusal, invitation) = await WaitingInvitationAsync(data, reader, now);
                if (refusal is not null) return refusal;
                if (myEmail is null || myEmail != invitation!.Email)
                    return new("InvitationId: that invitation was sent to another email address than your account's: only the account with that address answers it.");
                if (schema == "accept-invitation")
                {
                    var (ok, member) = await reader.TryGetMemberAsync(invitation.WorkspaceId, me);
                    var (membersRead, members) = await reader.TryGetMembersAsync(invitation.WorkspaceId);
                    var (removedRead, removed) = await reader.TryGetRemovedMemberAsync(invitation.WorkspaceId, me);
                    if (!ok || !membersRead || !removedRead) return Unreadable("The workspace's people");
                    if (member is not null) return new("InvitationId: you are already in that workspace.");
                    if (removed is not null && !(invitation.CreatedAt > removed.At)) return new("InvitationId: you were removed from that workspace after this invitation was made. Ask its owner to withdraw it and invite you again.");
                    if (members.Count >= MaxMembers) return new($"That workspace is full: it has {MaxMembers} people, the most it may hold. Ask its owner to make room.");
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
                if (invitation!.WorkspaceId != route) return new("InvitationId: that invitation is not this workspace's: list-workspace-members names the ones waiting here.");
                data["CorrelationId"] = route;
                data["CancelledBy"] = me;
                break;
            }
            case "remove-member":
            {
                var target = Str(data, "MemberId")?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(target)) return new("MemberId is required: the person to remove, as list-workspace-members names them.");
                if (target == me) return new("MemberId: the owner does not remove themselves: hand-over-workspace hands it to a member, close-workspace closes it for everyone.");
                var (ok, member) = await reader.TryGetMemberAsync(route, target);
                if (!ok) return Unreadable("The workspace's people");
                if (member is null) return new("MemberId: that person is not in this workspace: list-workspace-members names who is.");
                data["MemberId"] = target;
                data["CorrelationId"] = route;
                data["RemovedBy"] = me;
                break;
            }
            case "leave-workspace":
            {
                var (ok, member) = await reader.TryGetMemberAsync(route, me);
                if (!ok) return Unreadable("The workspace's people");
                // The owner does not leave: alone, leaving would close it for good, and close-workspace is the command that asks first; with others in it, they hand it over first.
                if (member?.Role == WorkspaceRoles.Owner)
                    return new("You own this workspace: hand it to a member first (hand-over-workspace), or close it for everyone (close-workspace).");
                data["CorrelationId"] = route;
                data["MemberId"] = me;
                break;
            }
            case "hand-over-workspace":
            {
                var target = Str(data, "NewOwnerId")?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(target)) return new("NewOwnerId is required: the member who is to own it, as list-workspace-members names them.");
                if (target == me) return new("NewOwnerId: you own it already: it names the member who is to own it.");
                var (ok, member) = await reader.TryGetMemberAsync(route, target);
                if (!ok) return Unreadable("The workspace's people");
                if (member is null) return new("NewOwnerId: that person is not in this workspace: hand it only to a member (list-workspace-members names them; invite-member brings someone in first).");
                // Never to someone who cannot act on it: a closed account opens no workspace, so it would be left with no owner.
                var (targetRead, targetAccount) = await reader.TryGetAccountAsync(target);
                if (!targetRead) return Unreadable("The workspace's people");
                if (targetAccount is null || targetAccount.ClosedAt is not null) return new("NewOwnerId: that member's account is closed: hand it to someone who still works here.");
                var (membershipsRead, theirs) = await reader.TryGetMembershipsAsync(target);
                if (!membershipsRead) return Unreadable("The workspace's people");
                if (theirs.Count(m => m.Role == WorkspaceRoles.Owner) >= MaxOwned)
                    return new($"NewOwnerId: that member owns {MaxOwned} workspaces already, the most one person may: hand it to someone else, or they close one first.");
                data["CorrelationId"] = route;
                data["NewOwnerId"] = target;
                data["HandedBy"] = me;
                break;
            }
            case "set-member-role":
            {
                var target = Str(data, "MemberId")?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(target)) return new("MemberId is required: the member whose role this sets, as list-workspace-members names them.");
                if (target == me) return new("MemberId: nobody changes their own role. The owner's changes only by hand-over-workspace.");
                var role = Str(data, "RoleId");
                if (role == WorkspaceRoles.Owner) return new("RoleId: the owner's role is given only by hand-over-workspace.");
                if (role is null || !WorkspaceSystemRoles.IsSystem(role)) return new("RoleId: no such role. list-workspace-roles names them.");
                var (ok, member) = await reader.TryGetMemberAsync(route, target);
                var (mineRead, mine) = await reader.TryGetMemberAsync(route, me);
                if (!ok || !mineRead) return Unreadable("The workspace's people");
                if (member is null) return new("MemberId: that person is not in this workspace: list-workspace-members names who is.");
                if (member.Role == WorkspaceRoles.Owner) return new("MemberId: the owner's role changes only by hand-over-workspace.");
                if (member.Role == role) return new($"RoleId: that member is {role} already.");
                if (!WorkspaceSystemRoles.CanAssign(mine?.Role, member.Role, role)) return new($"RoleId: your role may not change {member.Role} to {role}. list-workspace-roles says who may.");
                data["MemberId"] = target;
                data["CorrelationId"] = route;
                data["SetBy"] = me;
                break;
            }
            case "disconnect-directory":
            {
                var (ok, workspace) = await reader.TryGetAccountAsync(route);
                if (!ok) return Unreadable("The workspace");
                if (workspace?.Directory is null) return new("This workspace is connected to no directory.");
                data["CorrelationId"] = route;
                data["DisconnectedBy"] = me;
                break;
            }
            case "close-workspace":
            {
                // Closing is for good, and a job running is on its bill: its people stop what they ordered first.
                var (ok, live) = await market.TryGetOrdersAsync(route, null, liveOnly: true, 1);
                if (!ok) return Unreadable("The workspace's orders");
                if (live.Count > 0) return new($"This workspace has an order still running ({live[0].Id}): stop-job ends it, and get-orders names the ones left. Then close it.");
                data["CorrelationId"] = route;
                data["ClosedBy"] = me;
                break;
            }
        }
        ce.Data = data;
        return null;
    }

    private static WorkspaceRefusal Unreadable(string what) => new($"{what} could not be read; try again.", Unavailable: true);

    /// <summary>A string field as given, or null when absent or not a string: the schema refuses the wrong type after the edge, so the edge must not throw on it.</summary>
    private static string? Str(JsonObject data, string key) => data[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The caller's fact, written whatever was sent: gone when they have none, never left as the caller put it.</summary>
    private static void Write(JsonObject data, string key, string? value)
    {
        if (value is null) data.Remove(key);
        else data[key] = value;
    }

    private static async Task<(WorkspaceRefusal? Refusal, Invitation? Invitation)> WaitingInvitationAsync(JsonObject data, IDataReader reader, DateTime now)
    {
        var id = Str(data, "InvitationId")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(id) || !Guid.TryParse(id, out _)) return (new("InvitationId is required: the invitation's id, as list-invitations or list-workspace-members name it."), null);
        var (ok, invitation) = await reader.TryGetInvitationAsync(id);
        if (!ok) return (Unreadable("The invitation"), null);
        if (invitation is null) return (new("InvitationId: there is no such invitation: list-invitations names the ones waiting for you."), null);
        if (!invitation.IsWaiting(now))
            return (new(invitation.Status == Invitation.Pending
                ? "InvitationId: that invitation has expired: ask someone in the workspace to invite you again."
                : $"InvitationId: that invitation is no longer waiting: it was {invitation.Status}."), null);
        data["InvitationId"] = id;
        return (null, invitation);
    }
}

/// <summary>An email as invitations are matched on it: trimmed, lower case, one '@' with something on both sides, no spaces; null otherwise.</summary>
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
