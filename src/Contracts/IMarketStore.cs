using Windlet.Contracts.Model.Platform;

namespace Windlet.Contracts;

/// <summary>
/// The orders and the nodes as Windlet.Market's facts left them: the read model Windlet.Synchroniser folds them into, in the
/// index every account shares (an order in the ordering account's partition, a node in its operator's). Every method answers
/// <c>(Success, value)</c>: Success=false means the STORE could not answer, never that the value is absent. Lists are newest
/// first. A read lags the market's fact by the fold: a door that must see its command's effect waits for it (Settle). A node's
/// driver, build, devices and when it was last heard are not the market's: they are its latest readings, read from Windlet.Telemetry's
/// index, every node's joined in.
/// </summary>
public interface IMarketStore
{
    /// <summary>The order with this id, whichever account placed it: an id is the platform's, so a second account's is refused at the edge.</summary>
    Task<(bool Success, Order? Order)> TryGetOrderAsync(string orderId);

    /// <summary>The account's orders, newest first; <paramref name="phase"/> narrows to one, <paramref name="liveOnly"/> to those not ended.</summary>
    Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersAsync(string tenantId, string? phase, bool liveOnly, int limit);

    /// <summary>How many of the account's orders have not ended, and how many of those are still queued: counted, however many there are.</summary>
    Task<(bool Success, long Live, long Queued)> TryCountLiveOrdersAsync(string tenantId);

    /// <summary>The orders placed on a node, by the node's id, whoever holds them, newest first.</summary>
    Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersOnNodeAsync(string nodeId, int limit);

    /// <summary>The orders whose job ran on a node at some time in a window, whoever holds them: started by <paramref name="to"/>, and not ended before <paramref name="from"/>, most recently started first.</summary>
    Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersRunOnNodeAsync(string nodeId, DateTime from, DateTime to, int limit);

    /// <summary>The orders placed on a node and not ended, every node: what get-menu's available_now leaves free.</summary>
    Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetLivePlacedOrdersAsync();

    /// <summary>Every account's orders whose output is still pending: the disk their nodes keep for them until the output is stored or failed.</summary>
    Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetPendingOutputOrdersAsync();

    /// <summary>Every account's orders billed more than nothing whose cash is not drawn yet, newest end first, at most limit (Windlet.Ui#96): what funding-pm aligns on.</summary>
    Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetUndrawnRunsAsync(int limit);

    /// <summary>Makes what the Synchroniser last wrote searchable: it writes without waiting for the index's refresh (about a
    /// second), so a search right after a fact it told would miss it. Whether the store answered.</summary>
    Task<bool> RefreshAsync();

    /// <summary>The account's nodes; with <paramref name="withReadings"/>, their latest readings joined in (and the read fails when the telemetry does not answer).</summary>
    Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetNodesAsync(string tenantId, bool withReadings = false);

    /// <summary>One node of the account by name; with <paramref name="withReadings"/>, its latest readings joined in.</summary>
    Task<(bool Success, NodeRecord? Node)> TryGetNodeAsync(string tenantId, string name, bool withReadings = false);

    /// <summary>One node by its id, whichever account it is of (an id is the platform's, a name one account's); with <paramref name="withReadings"/>, its latest readings joined in.</summary>
    Task<(bool Success, NodeRecord? Node)> TryGetNodeByIdAsync(string nodeId, bool withReadings = false);

    /// <summary>The node whose current key has this hash, whichever account it is: the node's door.</summary>
    Task<(bool Success, NodeRecord? Node)> TryFindNodeByKeyHashAsync(string keyHash);

    /// <summary>Every node that holds a key, every account: get-menu's offered and available_now.</summary>
    Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetKeyedNodesAsync();

    /// <summary>Every account's orders not ended, oldest first: what the market's process manager supervises.</summary>
    Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetLiveOrdersAsync();

    /// <summary>Every node of every account: what the market's process manager supervises.</summary>
    Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetAllNodesAsync();

    /// <summary>Windlet.Telemetry's own word on whether it is current; null when it never gave one.</summary>
    Task<(bool Success, TelemetryPulse? Pulse)> TryGetTelemetryPulseAsync();
}
