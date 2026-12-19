using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Storage;

namespace Windlet.Services.Platform;

/// <summary>
/// One of an account's own settings the edge knows: what it governs, the values it takes, and the one it holds until set. A setting
/// that also takes a value of its own shape (<paramref name="Other"/>: the value written one way, or the refusal naming Value) lists
/// its named values in Values and takes the rest by that shape. One of <paramref name="WorkspaceOnly"/> means nothing on a person's own account, which neither lists nor takes it.
/// </summary>
public sealed record TenantSettingDefinition(string Name, string Label, IReadOnlyList<string> Values, string Default, string Description,
    Func<string, (string? Value, string? Refusal)>? Other = null, bool WorkspaceOnly = false)
{
    /// <summary>The value as text, the way Accounting records it, or the refusal naming Value and the values it takes.</summary>
    public (string? Value, string? Refusal) Canonical(JsonNode? value)
    {
        var text = value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>().Trim() : null;
        if (text is not null && Values.Contains(text, StringComparer.Ordinal)) return (text, null);
        if (text is not null && Other is not null) return Other(text);
        return (null, $"Value must be one of {string.Join(", ", Values)} for {Name}.");
    }

    /// <summary>The value this setting holds: the one the account set, when it is one this catalogue takes, else the default.</summary>
    public string ValueOf(PlatformSetting? set) =>
        set is null ? Default
        : Values.Contains(set.Value, StringComparer.Ordinal) ? set.Value
        : Other?.Invoke(set.Value) is ({ } shaped, null) ? shaped
        : Default;
}

/// <summary>
/// An account's own settings (Windlet.Ui#47 decision 9): what its person or agent chooses for it, set on its own lane
/// (<c>set-setting</c>) and read there (<c>get-settings</c>). Each is a fact on the account's stream in Windlet.Accounting; this
/// catalogue is what each one means, the values it takes and the one it holds until set. A new setting is one entry here and its
/// name in set-setting's Name enum (a test holds the two equal).
/// </summary>
public static class TenantSettings
{
    public const string NodeUpgrades = "node.upgrades";
    public const string Manual = "manual";
    public const string Automatic = "automatic";
    public const string OwnStore = "storage.own_store";
    public const string DirectoryAdmits = "directory.admits";
    public const string Everyone = "everyone";
    public const string Invited = "invited";

    public static readonly IReadOnlyList<TenantSettingDefinition> All =
    [
        new(NodeUpgrades, "How the account's nodes upgrade", [Manual, Automatic], Manual,
            "How the nodes this account hosts move to a newer build of the node (Windlet.Ui#34). manual: a node stays on its build until its owner runs the installer again on its host (a windlet-node member: curl -fsSL https://github.com/windlet-io/Windlet.Node/releases/latest/download/install-member.sh | sudo sh; a Windlet.Node: curl -fsSL https://erske.upcloudobjects.com/windlet-releases/windlet-node/install.sh | sudo sh); the node's log says when a newer build is released. automatic: a node upgrades itself to the build the platform wants, only while no order runs or is placed on it, checked against its release (a windlet-node member against the release's SHA256SUMS, a Windlet.Node against Windlet's release key), and back to its last build if the new one does not come up. A node whose installer is older than self-upgrading does not: it stays on its build until its owner runs the install command again once, and upgrades itself from then on."),
        new(OwnStore, "The account's own store, for its orders' outputs and inputs", [Storage.OwnStore.Windlet], Storage.OwnStore.Windlet,
            "Where the outputs of this account's orders, and the files their jobs land, are written (Windlet.Ui#288). windlet: the platform's storage, as get-job-output and "
            + "get-storage serve it. Or the team's own store, its kind first: an S3-compatible bucket, s3:https://<endpoint>/<bucket>[/<prefix>]"
            + "?region=<region> (region us-east-1 when left out), or an Azure Blob container, azure-blob:https://<account>.blob.core.windows.net/"
            + "<container>[/<prefix>], or a directory on one of the account's own nodes, local:<node>:/<path>, where every order of the account then runs, so nothing leaves that machine: each order's output is written by the node that ran it to <prefix>/orders/<order>/output.tar there, and each "
            + "file its job lands to <prefix>/landed/<order>/<name>, signed "
            + "with a key that only the team's machines hold (a local: store needs none) (windlet-node member's WINDLET_NODE_MEMBER_STORE, the same value, with "
            + "WINDLET_NODE_MEMBER_STORE_KEY_ID, an S3 access key id or the Azure storage account's name, and WINDLET_NODE_MEMBER_STORE_KEY, its secret "
            + "or the account key), never sent to the platform, which cannot read the store. Then "
            + "get-job-output answers where it is, its size, its SHA-256 and its listing, and no download URL; it counts toward no quota of the "
            + "platform's and nothing expires it there. A node with no key for that store fails the order's output, naming it, and keeps a "
            + "landed file on the order's disk, its logs saying why. It applies to an output stored after it is set, and to the files of an order that lands its first file after it: an order keeps landing where its first file went. "
            + "A job also reads from it: run-job's Inputs store:<key> is <prefix>/<key> there, read at /input/<key>, and orders/<order>/ an earlier output kept there, "
            + "each read by the node with the same key; set to windlet, a store: input is refused.",
            text => OwnStoreValue(text)),
        new(DirectoryAdmits, "Who the company sign-in lets in", [Everyone, Invited], Everyone,
            "Whom a workspace connected to its company's Microsoft Entra or Google directory takes in when they sign in with it (Windlet.Ui#41). everyone: anyone of that directory is a member from their first sign-in, with no invitation. invited: only someone with an invitation waiting (invite-member) at the email address the directory gives them, or at that of the Windlet account they are signed in to as they do; anyone else of the company is refused. It decides who becomes a member from then on: those already in stay until remove-member. Set before a directory is connected, it holds from the moment one is.",
            WorkspaceOnly: true),
    ];

    /// <summary>Whether a workspace takes in only those it invited.</summary>
    public static bool AdmitsInvitedOnly(IReadOnlyList<PlatformSetting> set) => Find(DirectoryAdmits)!.ValueOf(set.FirstOrDefault(s => s.Name == DirectoryAdmits)) == Invited;

    private static (string? Value, string? Refusal) OwnStoreValue(string text) => Storage.OwnStore.Parse(text) switch
    {
        ({ } store, _) => (store.Url, null),
        (null, { } refusal) => (null, refusal),
        _ => (Storage.OwnStore.Windlet, null)
    };

    /// <summary>The team's own store an account's outputs go to, or null for the platform's.</summary>
    public static OwnStore? StoreOf(IReadOnlyList<PlatformSetting> set) =>
        Storage.OwnStore.Parse(Find(OwnStore)!.ValueOf(set.FirstOrDefault(s => s.Name == OwnStore))).Store;

    public static TenantSettingDefinition? Find(string? name) => All.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));
}
