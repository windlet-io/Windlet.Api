namespace Windlet.Contracts.Model.Platform;

/// <summary>
/// An account: a person's own (the Hanko user id is the tenant id), holding up to <see cref="MaxAgentKeys"/> agent keys, its nodes and what it ordered;
/// or a workspace (<see cref="IsWorkspace"/>, Windlet.Ui#93), an account of its own that several people work in with their own credentials,
/// which holds no key of its own yet.
/// </summary>
public sealed class Account
{
    public required string Id { get; init; }
    public string? Email { get; set; }
    public DateTime CreatedAt { get; init; }
    public DateTime? ClosedAt { get; set; }
    /// <summary><see cref="AccountKinds"/>: a person's own, or a workspace.</summary>
    public string Kind { get; set; } = AccountKinds.Individual;
    /// <summary>A workspace's name, as its people see it.</summary>
    public string? Name { get; set; }
    /// <summary>A workspace's owner: the person who created it, or was handed it.</summary>
    public string? OwnerId { get; set; }
    /// <summary>The company's directory a workspace is entered through (Windlet.Ui#41); null with none.</summary>
    public WorkspaceDirectory? Directory { get; set; }
    public bool IsWorkspace => Kind == AccountKinds.Workspace;
    /// <summary>The legal entity its invoices name (Windlet.Ui#96); null until it is set.</summary>
    public BillingIdentity? Billing { get; set; }

    /// <summary>SHA-256 hex of the one key the account held before it could hold several, its <see cref="DefaultKeyId"/>. NEVER served.</summary>
    public string? KeyHash { get; set; }
    /// <summary>Who that key was issued to.</summary>
    public string KeyLabel { get; set; } = string.Empty;
    public DateTime? KeyCreatedAt { get; set; }
    /// <summary>The keys added since, each with its own id.</summary>
    public List<AgentKey> ApiKeys { get; init; } = [];
    /// <summary>The most agent keys an account holds at once.</summary>
    public const int MaxAgentKeys = 10;
    /// <summary>What a key's use is kept under: a hash of its hash, the same for a key of either kind, which opens nothing.</summary>
    public static string UseIdOf(string hash) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(hash)))[..16];
    /// <summary>The id of the key <see cref="KeyHash"/> holds.</summary>
    public const string DefaultKeyId = "default";
    /// <summary>What an account at <see cref="MaxAgentKeys"/> is told when a new key is asked of it.</summary>
    public static readonly string KeysFull = $"This account holds {MaxAgentKeys} agent keys, the most it may. Revoke one first: revoke-api-key with its KeyId from get-account's keys, or on the account page. Then ask again.";
    /// <summary>The instant of the account's last change, as the store folded it: what tells a fold that has not caught up from one that moved on.</summary>
    public DateTime? ChangedAt { get; set; }

    public List<NodeRecord> Nodes { get; } = [];

    /// <summary>Every agent key the account holds, oldest first.</summary>
    public IReadOnlyList<AgentKey> AgentKeys =>
        KeyHash is { Length: > 0 } hash ? [new AgentKey(DefaultKeyId, KeyLabel, hash, KeyCreatedAt), .. ApiKeys] : ApiKeys;

    public bool HoldsMostKeys => AgentKeys.Count >= MaxAgentKeys;

    /// <summary>The agent key a hash is, while the account is open; null when it holds no such key.</summary>
    public AgentKey? AgentKeyOf(string apiKeyHash) =>
        ClosedAt is null ? AgentKeys.FirstOrDefault(k => string.Equals(k.Hash, apiKeyHash, StringComparison.Ordinal)) : null;

    /// <summary>Whether a key (by its SHA-256 hex) opens this account as its agent: only while the account holds it and is open.</summary>
    public bool OpensWith(string apiKeyHash) => AgentKeyOf(apiKeyHash) is not null;

    /// <summary>The node a key (by its hash) opens on this account, or null.</summary>
    public NodeRecord? NodeOpenedBy(string apiKeyHash) =>
        ClosedAt is null ? Nodes.FirstOrDefault(n => n.KeyHash is { Length: > 0 } h && string.Equals(h, apiKeyHash, StringComparison.Ordinal)) : null;
}

/// <summary>A company's directory: microsoft or google, and the provider's own id of it, the Entra tenant id or the Google Workspace domain.</summary>
public sealed record WorkspaceDirectory(string Provider, string Id, DateTime? ConnectedAt = null);

/// <summary>Someone the owner removed from a workspace, at the email they had there.</summary>
public sealed record RemovedMember(string? Email, DateTime At);

/// <summary>One of an account's agent keys: its id, who it was issued to, and its SHA-256 hex, which is NEVER served.</summary>
public sealed record AgentKey(string Id, string Label, string Hash, DateTime? CreatedAt);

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
    /// <summary>When the node's key was revoked; null while it holds one, and for a node that never did.</summary>
    public DateTime? KeyRevokedAt { get; set; }
    /// <summary>Who the key was issued to: the node's name when it registered.</summary>
    public string? KeyLabel { get; set; }
    /// <summary>registered (not brought up yet) | up (the market found it heard) | lost (the market found it silent past the bound).</summary>
    public string State { get; set; } = NodeStates.Registered;
    /// <summary>What its account set of its settings, by name (Windlet.Ui#154). Null when that could not be read: the node is then told nothing.</summary>
    public IReadOnlyDictionary<string, long>? Settings { get; set; } = new Dictionary<string, long>();
    /// <summary>What it said of its settings in its latest readings (Windlet.Telemetry's). Null: nothing, its build takes none.</summary>
    public System.Text.Json.Nodes.JsonObject? SettingsSaid { get; set; }
    /// <summary>The driver of its latest readings (Windlet.Telemetry's).</summary>
    public string? Driver { get; set; }
    /// <summary>When the edge took its latest readings: when the node was last heard. Null: never.</summary>
    public DateTime? ObservedAt { get; set; }
    /// <summary>The devices as the node last reported them (Windlet.Telemetry's): windlet-node's get-hardware-state device, verbatim, with availability.</summary>
    public System.Text.Json.Nodes.JsonArray Devices { get; set; } = [];
    /// <summary>The host memory the node's jobs share, as its latest readings said (Windlet.Telemetry's). Null: they said none.</summary>
    public long? HostMemoryBytes { get; set; }
    /// <summary>The commit the node was built from, as its latest readings said (Windlet.Telemetry's). Null: they said none.</summary>
    public string? Build { get; set; }
    /// <summary>How fast the node downloaded from the platform's registry when it started, as only an older build measured it, in bytes a second, as its latest readings said (Windlet.Telemetry's). Null: they said none. The administrators' alone.</summary>
    public long? DownloadBytesPerSecond { get; set; }
    /// <summary>When that download ended. Null with it.</summary>
    public DateTime? DownloadMeasuredAt { get; set; }
    /// <summary>The nominal speed of the node's network interface, in megabits a second, as its latest readings said. Null: they said none. The administrators' alone.</summary>
    public long? LinkMbps { get; set; }
    public long? FreeDiskBytes { get; set; }
    /// <summary>The most an order's image may take on the node, as its latest readings said (Windlet.Ui#62). Null: they said none, and it pulls any image.</summary>
    public long? ImageBoundBytes { get; set; }
    /// <summary>The room left for images on the disk the node's engine pulls to, past its disk floor, as its latest readings said (Windlet.Ui#106). Null: they said none. For telling: placement holds an image only to the bound.</summary>
    public long? ImageRoomBytes { get; set; }
    /// <summary>Whether the node is draining to upgrade itself, as its latest readings said (Windlet.Ui#34): no order is placed on it, the ones it runs run to their end.</summary>
    public bool Draining { get; set; }
    /// <summary>Whether the node offers an order a network, as its latest readings said (Windlet.Ui#104): an order that asks for one goes only to a node that does.</summary>
    public bool JobNetwork { get; set; }
    /// <summary>Whether the node offers an order a port, as its latest readings said (Windlet.Ui#104), which it says while it holds its tunnel to the gateway: an order that asks for one goes only to a node that does.</summary>
    public bool JobPort { get; set; }
    /// <summary>Whether the node takes what a job moves into /land as it runs, as its latest readings said (Windlet.Ui#108): an order that asks goes only to a node that does.</summary>
    public bool JobLand { get; set; }
    /// <summary>The node's contract its latest readings spoke (Windlet.Ui#34), as the edge read it: null for readings kept before it said. Held or served by the API's NodeContract.</summary>
    public int? Contract { get; set; }
    /// <summary>The last build the node's installer put back because it did not come up, as its latest readings said (Windlet.Ui#34). Null: they said none.</summary>
    public string? FailedBuild { get; set; }
    /// <summary>Where a node of the fleet is on the market (<see cref="NodeStatuses"/>); null for a node registered on an account until it is closed or retired.</summary>
    public string? Status { get; set; }
    /// <summary>The onboarding token's SHA-256 hex, while the node is onboarding. NEVER served.</summary>
    public string? TokenHash { get; set; }
    /// <summary>When the onboarding token stops working, while the node is onboarding.</summary>
    public DateTime? ExpiresAt { get; set; }
    /// <summary>The person whose session or agent first sent onboard-node for it (Windlet.Ui#223): a workspace's member manages only the nodes they brought on. Null for one
    /// registered by its operator, brought on by an administrator, or onboarded before it was kept.</summary>
    public string? BroughtOnBy { get; set; }
    public DateTime? OnboardedAt { get; set; }
    public DateTime? RetiredAt { get; set; }
    /// <summary>Since when the market has said the node idle: open and up with no order placed on it for longer than market.idle_node_seconds (Windlet.Ui#204); null while it is not.</summary>
    public DateTime? IdleSince { get; set; }

    /// <summary>Whether the market places on it: a node of the fleet once opened, a node registered on an account until it is closed.</summary>
    public bool OnMarket => Status is null or NodeStatuses.Open;
}

/// <summary>A node of the fleet's lifecycle, as Windlet.Market's Hosting names it.</summary>
public static class NodeStatuses
{
    public const string Onboarding = "onboarding";
    public const string Onboarded = "onboarded";
    public const string Open = "open";
    public const string Closed = "closed";
    public const string Retired = "retired";
}

public static class NodeStates
{
    public const string Registered = "registered";
    public const string Up = "up";
    public const string Lost = "lost";
}
