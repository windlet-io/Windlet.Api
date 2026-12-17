using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// The node's contract with the platform (Windlet.Ui#34): what its readings, its facts and the placements it reads mean, by a version the
/// node sends as its readings' Contract. The platform serves <see cref="Current"/> and the one before it; a node below is held: up and
/// counted, never placed on, and its owner reads why (get-nodes, get-node, get-fleet-node) and its log says it (the readings' answer).
/// A node that names no contract speaks 1 when its readings name its build, which every build since the host memory floors does, and 0
/// when they do not: a build from before, which names no host memory either.
/// </summary>
public static class NodeContract
{
    public const int Current = 3;

    /// <summary>The contract windlet-node member speaks, as windlet-node's crates/member README defines it: contract 2 with its names its own
    /// (WINDLET_NODE_MEMBER_ settings, windlet-node-member/ facts, windlet-node-member-tunnel), wanted on the build windlet-node's latest release names.</summary>
    public const int Member = 3;

    public const int Oldest = Current - 1;

    public static int Of(int? said, string? build) => said ?? (build is null ? 0 : 1);

    public static bool Held(int contract) => contract < Oldest;

    public static bool Held(NodeRecord node) => node.ObservedAt is not null && Held(Of(node.Contract, node.Build));

    /// <summary>Why a node is held, in words its owner acts on; null when it is served or has sent no readings yet.</summary>
    public static string? Why(NodeRecord node) => Held(node) ? Why(Of(node.Contract, node.Build)) : null;

    public static string? Why(int contract) => Held(contract)
        ? $"This node's build speaks the node's contract {contract}, and the platform serves {Oldest} and {Current}: no order is placed on it until its owner moves it to windlet-node member, the node that replaces the earlier one (Windlet.Node, archived), keeping its node and key, as the Connect a machine guide (/docs/connect-a-machine) says under Move a machine from Windlet.Node: Windlet.Node stopped, its disk helper settings removed, its settings and key carried into /etc/windlet-node-member/env, then curl -fsSL {NodeOnboarding.Installer} | sudo sh."
        : null;
}
