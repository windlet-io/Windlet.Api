using Windlet.Contracts.Model.Platform;

namespace Windlet.Contracts;

/// <summary>
/// The orders and the nodes as Windlet.Market's facts left them: the read model Windlet.Synchroniser folds them into, in the
/// index every account shares (an order in the ordering account's partition, a node in its operator's). Every method answers
/// <c>(Success, value)</c>: Success=false means the STORE could not answer, never that the value is absent. Lists are newest
/// first. A read lags the market's fact by the fold: a door that must see its command's effect waits for it (Settle).
/// </summary>
public interface IMarketStore
{
    /// <summary>The order with this id, whichever account placed it: an id is the platform's, so a second account's is refused at the edge.</summary>
    Task<(bool Success, Order? Order)> TryGetOrderAsync(string orderId);

    /// <summary>The account's orders, newest first; <paramref name="phase"/> narrows to one, <paramref name="liveOnly"/> to those not ended.</summary>
    Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersAsync(string tenantId, string? phase, bool liveOnly, int limit);

    /// <summary>The orders placed on a node, by the node's id, whoever holds them, newest first.</summary>
    Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersOnNodeAsync(string nodeId, int limit);

    /// <summary>The orders placed on a node and not ended, every node: what get-menu's available_now leaves free.</summary>
    Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetLivePlacedOrdersAsync();

    Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetNodesAsync(string tenantId);

    Task<(bool Success, NodeRecord? Node)> TryGetNodeAsync(string tenantId, string name);

    /// <summary>The node whose current key has this hash, whichever account it is: the node's door.</summary>
    Task<(bool Success, NodeRecord? Node)> TryFindNodeByKeyHashAsync(string keyHash);

    /// <summary>Every node that holds a key, every account: get-menu's offered and available_now.</summary>
    Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetKeyedNodesAsync();
}
