using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// What the market's process manager reads when it aligns (market-pm, Windlet.ProcessManagers): every account's live orders with
/// the floors they were taken with, every node with its state, its latest readings and the host memory its jobs share, and
/// whether the telemetry is current.
/// Served to the platform credential only: it names every account's orders and every node's hardware.
/// </summary>
public static class MarketBoardQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market, Menu menu)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-market-board",
            Version: "1.0",
            Description: "The market as its process manager decides on it: every account's live orders (oldest first) with their floors (host_memory_bytes null when the size has none), where each is placed and since when it is running or asked to stop; every node with its state, its status on the market (onboarding, onboarded, open, closed, retired; null for a node registered on an account, placed on until closed), whether it holds a key, when it was last heard, its build (the commit it was built from; null when its readings said none), its latest devices, the host memory its jobs share (null when its readings said none) and the device memory floor of the smallest size it sells (no order with a smaller floor is placed on it; null when its readings named none); and the telemetry's pulse (when it last said it was current, and whether it had read every reading by then). Platform only. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The market's board. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["orders", "nodes", "telemetry"],
                    "properties": {
                      "orders": { "type": "array", "items": { "type": "object", "properties": {
                        "order": { "type": "string" }, "tenant_id": { "type": "string" }, "queued_at": { "type": "string", "format": "date-time" },
                        "deadline_seconds": { "type": ["integer", "null"] }, "memory_bytes": { "type": "integer" }, "compute_api": { "type": "string" },
                        "compute_version": { "type": ["string", "null"] }, "host_memory_bytes": { "type": ["integer", "null"] }, "node_id": { "type": ["string", "null"] }, "device": { "type": ["string", "null"] },
                        "started_at": { "type": ["string", "null"], "format": "date-time" }, "stopping_since": { "type": ["string", "null"], "format": "date-time" } } } },
                      "nodes": { "type": "array", "items": { "type": "object", "properties": {
                        "node_id": { "type": "string" }, "tenant_id": { "type": "string" }, "name": { "type": "string" }, "state": { "type": "string" }, "status": { "type": ["string", "null"] },
                        "holds_key": { "type": "boolean" }, "heard_at": { "type": ["string", "null"], "format": "date-time" }, "driver": { "type": ["string", "null"] }, "build": { "type": ["string", "null"], "description": "The commit the node was built from, its full sha. Null: the node did not say (one built before it did)." },
                        "devices": { "type": "array" }, "host_memory_bytes": { "type": ["integer", "null"] }, "smallest_memory_bytes": { "type": ["integer", "null"] } } } },
                      "telemetry": { "type": "object", "properties": {
                        "pulse_at": { "type": ["string", "null"], "format": "date-time" }, "caught_up": { "type": "boolean" } } }
                    }
                  }
                }
                """,
            Execute: async (_, _) =>
            {
                var (ordersRead, orders) = await market.TryGetLiveOrdersAsync();
                var (nodesRead, nodes) = await market.TryGetAllNodesAsync();
                var (pulseRead, pulse) = await market.TryGetTelemetryPulseAsync();
                if (!ordersRead || !nodesRead || !pulseRead) return QueryResult.Unavailable("UNAVAILABLE", "The market could not be read; try again in a moment.");
                return QueryResult.Ok(new
                {
                    orders = orders.Select(Order).ToArray(),
                    nodes = nodes.Select(n => Node(n, menu)).ToArray(),
                    telemetry = new { pulse_at = pulse?.PulseAt, caught_up = pulse?.CaughtUp == true }
                });
            },
            Scope: QueryLanes.Platform));
    }

    private static object Order(Order o) => new
    {
        order = o.Id, tenant_id = o.AccountId, queued_at = o.QueuedAt, deadline_seconds = o.DeadlineSeconds, memory_bytes = o.MemoryBytes,
        compute_api = o.ComputeApi, compute_version = o.ComputeVersion, host_memory_bytes = o.HostMemoryBytes, node_id = o.NodeId, device = o.Device, started_at = o.StartedAt,
        stopping_since = o.StoppingSince
    };

    private static object Node(NodeRecord n, Menu menu) => new
    {
        node_id = n.Id, tenant_id = n.AccountId, name = n.Name, state = n.State, status = n.Status, holds_key = n.KeyHash is not null, heard_at = n.ObservedAt,
        driver = n.Driver, build = n.Build, devices = n.Devices.DeepClone(), host_memory_bytes = n.HostMemoryBytes, smallest_memory_bytes = Placement.SmallestFloor(n, menu)
    };
}
