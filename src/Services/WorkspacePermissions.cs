using Windlet.Contracts.Model.Platform;

namespace Windlet.Services;

/// <summary>One thing a workspace's role may open: a key a command names on its schema as <c>x-permission</c>.</summary>
public sealed record WorkspacePermission(string Key, string Description);

/// <summary>
/// The catalogue of what a workspace's roles may open, in code (Windlet.Ui#172, Remundo's <c>Permissions</c>). A command's schema names a key, so what a
/// caller cannot send is left out of their catalogue without a payload; a key not in this list opens nothing.
/// </summary>
public static class WorkspacePermissions
{
    public const string NodesManage = "NodesManage";
    public const string NodesBringOn = "NodesBringOn";
    public const string MemberRolesEdit = "MemberRolesEdit";

    public static readonly IReadOnlyList<WorkspacePermission> All =
    [
        new(NodesBringOn, "Bring a machine of your own on and take it off: onboard a node, then open, close and retire the nodes you brought on."),
        new(NodesManage, "Manage every machine of the workspace, whoever brought it on: open, close and retire any node, and send onboard-node again for one still onboarding."),
        new(MemberRolesEdit, "Set a member's role.")
    ];

    public static bool Exists(string? key) => key is not null && All.Any(p => p.Key == key);
}

/// <summary>A locked role of every workspace: what it is called and the keys it holds.</summary>
public sealed record WorkspaceSystemRole(string Id, string Name, string Description, IReadOnlySet<string> Permissions);

/// <summary>
/// The locked system roles and who may give which (Windlet.Ui#172, Remundo's <c>ClientRoles</c>). The role is read from the person's Member document on
/// every request, so a change holds from their next call, for their session and for their agents' keys alike. A person's own account holds every key.
/// </summary>
public static class WorkspaceSystemRoles
{
    private static readonly IReadOnlySet<string> AllKeys = WorkspacePermissions.All.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> AdminKeys = new HashSet<string>(StringComparer.Ordinal) { WorkspacePermissions.NodesBringOn, WorkspacePermissions.NodesManage };
    private static readonly IReadOnlySet<string> MemberKeys = new HashSet<string>(StringComparer.Ordinal) { WorkspacePermissions.NodesBringOn };
    private static readonly IReadOnlySet<string> NoKeys = new HashSet<string>(StringComparer.Ordinal);

    public static readonly IReadOnlyList<WorkspaceSystemRole> System =
    [
        new(WorkspaceRoles.Owner, "Owner", "Holds every permission, and alone changes the workspace's settings, removes people, hands it over and closes it. Given only by hand-over-workspace.", AllKeys),
        new(WorkspaceRoles.Admin, "Admin", "Works in the workspace as a member does, and manages every machine of it, whoever brought it on.", AdminKeys),
        new(WorkspaceRoles.Member, "Member", "Works in the workspace: runs jobs on its machines, invites people, and brings machines of their own on and takes them off.", MemberKeys)
    ];

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Assignable = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        [WorkspaceRoles.Owner] = [WorkspaceRoles.Admin, WorkspaceRoles.Member]
    };

    public static bool IsSystem(string? role) => System.Any(r => r.Id == role);

    /// <summary>What a role holds; an unknown role holds nothing.</summary>
    public static IReadOnlySet<string> PermissionsOf(string? role) => System.FirstOrDefault(r => r.Id == role)?.Permissions ?? NoKeys;

    /// <summary>The roles someone holding this role may give, and take away.</summary>
    public static IReadOnlyList<string> AssignableBy(string? role) => role is not null && Assignable.TryGetValue(role, out var roles) ? roles : [];

    public static bool CanAssign(string? assigner, string current, string next) => AssignableBy(assigner).Contains(next) && AssignableBy(assigner).Contains(current);

    /// <summary>The roles holding a key, as a refusal names them: "owner or admin".</summary>
    public static string HoldersOf(string key) => string.Join(" or ", System.Where(r => r.Permissions.Contains(key)).Select(r => r.Id));
}
