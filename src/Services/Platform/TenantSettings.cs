using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>One of an account's own settings the edge knows: what it governs, the values it takes, and the one it holds until set.</summary>
public sealed record TenantSettingDefinition(string Name, string Label, IReadOnlyList<string> Values, string Default, string Description)
{
    /// <summary>The value as text, the way Accounting records it, or the refusal naming Value and the values it takes.</summary>
    public (string? Value, string? Refusal) Canonical(JsonNode? value)
    {
        var text = value is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>().Trim() : null;
        return text is not null && Values.Contains(text, StringComparer.Ordinal)
            ? (text, null)
            : (null, $"Value must be one of {string.Join(", ", Values)} for {Name}.");
    }

    /// <summary>The value this setting holds: the one the account set, when it is one this catalogue takes, else the default.</summary>
    public string ValueOf(PlatformSetting? set) =>
        set is not null && Values.Contains(set.Value, StringComparer.Ordinal) ? set.Value : Default;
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

    public static readonly IReadOnlyList<TenantSettingDefinition> All =
    [
        new(NodeUpgrades, "How the account's nodes upgrade", [Manual, Automatic], Manual,
            "How the nodes this account hosts move to a newer build of the node (Windlet.Ui#34). manual: a node stays on its build until its owner runs the installer again on its host (a best-peer member: curl -fsSL https://github.com/behavioralstate/best-peer/releases/latest/download/install-member.sh | sudo sh; a Windlet.Node: curl -fsSL https://erske.upcloudobjects.com/windlet-releases/windlet-node/install.sh | sudo sh); the node's log says when a newer build is released. automatic: a node upgrades itself to the build the platform wants, only while no order runs or is placed on it, checked against its release (a best-peer member against the release's SHA256SUMS, a Windlet.Node against Windlet's release key), and back to its last build if the new one does not come up. A node whose installer is older than self-upgrading does not: it stays on its build until its owner runs the install command again once, and upgrades itself from then on.")
    ];

    public static TenantSettingDefinition? Find(string? name) => All.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));
}
