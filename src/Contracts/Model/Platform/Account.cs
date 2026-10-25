namespace Windlet.Contracts.Model.Platform;

/// <summary>
/// A person's account: their tenant (the Hanko user id is the tenant id). It holds ONE agent key at a time, its nodes, and
/// what it ordered. Nothing of Windlet is a workspace.
/// </summary>
public sealed class Account
{
    public required string Id { get; init; }
    public string? Email { get; set; }
    public DateTime CreatedAt { get; init; }
    public DateTime? ClosedAt { get; set; }

    /// <summary>SHA-256 hex of the current agent key. NEVER served.</summary>
    public string? KeyHash { get; set; }
    /// <summary>Who the key was issued to (an agent's label; the connection's name when it gave one).</summary>
    public string KeyLabel { get; set; } = string.Empty;
    public DateTime? KeyCreatedAt { get; set; }
    public DateTime? KeyLastUsedAt { get; set; }
    /// <summary>The instant of the account's last change, as the store folded it: what tells a fold that has not caught up from one that moved on.</summary>
    public DateTime? ChangedAt { get; set; }

    public List<NodeRecord> Nodes { get; } = [];

    /// <summary>Whether a key (by its SHA-256 hex) opens this account as its agent: only while it is the current key and the account is open.</summary>
    public bool OpensWith(string apiKeyHash) =>
        ClosedAt is null && KeyHash is { Length: > 0 } current && string.Equals(current, apiKeyHash, StringComparison.Ordinal);

    /// <summary>The node a key (by its hash) opens on this account, or null.</summary>
    public NodeRecord? NodeOpenedBy(string apiKeyHash) =>
        ClosedAt is null ? Nodes.FirstOrDefault(n => n.KeyHash is { Length: > 0 } h && string.Equals(h, apiKeyHash, StringComparison.Ordinal)) : null;
}

/// <summary>A machine at the edge that registered with the platform as this account's node, with a node-scoped key of its own: Windlet.Market's, read from the index.</summary>
public sealed class NodeRecord
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string AccountId { get; init; }
    /// <summary>SHA-256 hex of the node's key. NEVER served. Null once revoked.</summary>
    public string? KeyHash { get; set; }
    public DateTime RegisteredAt { get; init; }
    /// <summary>When the node's current key was issued: at its registration, or when its name was registered again.</summary>
    public DateTime? KeyCreatedAt { get; set; }
    /// <summary>registered (not brought up yet) | up (the market found it heard) | lost (the market found it silent past the bound).</summary>
    public string State { get; set; } = NodeStates.Registered;
    /// <summary>The driver of its latest readings (Windlet.Telemetry's).</summary>
    public string? Driver { get; set; }
    /// <summary>When the edge took its latest readings: when the node was last heard. Null: never.</summary>
    public DateTime? ObservedAt { get; set; }
    /// <summary>The devices as the node last reported them (Windlet.Telemetry's): best-peer's get-hardware-state device, verbatim, with availability.</summary>
    public System.Text.Json.Nodes.JsonArray Devices { get; set; } = [];
    /// <summary>The host memory the node gives each job, as its latest readings said (Windlet.Telemetry's). Null: they said none.</summary>
    public long? HostMemoryBytes { get; set; }
}

public static class NodeStates
{
    public const string Registered = "registered";
    public const string Up = "up";
    public const string Lost = "lost";
}
