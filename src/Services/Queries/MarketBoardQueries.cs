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
    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market, IDataReader reader)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-market-board",
            Version: "1.0",
            Description: "The market as its process manager decides on it: every account's live orders (oldest first) with their floors (host_memory_bytes null when the order has none), where each is placed and since when it is running or asked to stop; every node with its state, its status on the market (onboarding, onboarded, open, closed, retired; null for a node registered on an account, placed on until closed), whether it holds a key, when it was last heard, its build (the commit it was built from; null when its readings said none), its latest devices, the host memory its jobs share (null when its readings said none); and the telemetry's pulse (when it last said it was current, and whether it had read every reading by then). Each order carries its disk (disk_bytes), its image's layers as the platform's registry holds them (image_bytes, null for an image elsewhere; once a node gave it back because it unpacked past that node's image bound, one byte more than the largest such bound, Windlet.Ui#16), when it was placed (placed_at), its attempt, when it was queued again after a node failed it (requeued_at: its queue wait counts from there; null on the first attempt) and the nodes that failed it (tried_nodes, never placed on again), and the offers it accepts with their device names (accepted: own for one of the account's own cards, placed only on its own account's node with a card one of them names, sent as place-job's Offer; null for an order by size, an older kind, which is placed no more); each node the free disk its latest readings said (free_disk_bytes, null when they said none) and the most an order's image may take on it (image_bound_bytes, null when it set no bound: no order is placed on a node whose bound is under its image_bytes); outputs are the orders whose output is still pending (the order that ended after it started, with when it ended, the node that kept its disk and the disk), which market-pm fails past its bound; settings are the storage windows market-pm holds orders to (storage_input_seconds, storage_output_seconds) and how long a node may be open and up with nothing placed on it before market-pm tells it idle (market_idle_node_seconds, Windlet.Ui#204; 0: never), the platform's settings; a node's idle_since is the idle stretch already told and not ended, which market-pm tells no second time. Platform only. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The market's board. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["orders", "nodes", "telemetry", "outputs", "settings"],
                    "properties": {
                      "orders": { "type": "array", "items": { "type": "object", "properties": {
                        "order": { "type": "string" }, "tenant_id": { "type": "string" }, "queued_at": { "type": "string", "format": "date-time" },
                        "deadline_seconds": { "type": ["integer", "null"] }, "memory_bytes": { "type": "integer" }, "compute_api": { "type": "string" },
                        "compute_version": { "type": ["string", "null"] }, "host_memory_bytes": { "type": ["integer", "null"] }, "disk_bytes": { "type": ["integer", "null"] }, "image_bytes": { "type": ["integer", "null"] }, "network": { "type": ["string", "null"] }, "port": { "type": ["integer", "null"] }, "land": { "type": "boolean" }, "placed_at": { "type": ["string", "null"], "format": "date-time" }, "node_id": { "type": ["string", "null"] }, "device": { "type": ["string", "null"] },
                        "started_at": { "type": ["string", "null"], "format": "date-time" }, "stopping_since": { "type": ["string", "null"], "format": "date-time" },
                        "attempt": { "type": "integer" }, "requeued_at": { "type": ["string", "null"], "format": "date-time" }, "held_to": { "type": ["string", "null"], "description": "The one node of its account the order is placed on, the node whose own disk is the account's store (Windlet.Ui#288); null for any of its account's nodes" }, "tried_nodes": { "type": "array", "items": { "type": "string" } },
                        "accepted": { "type": ["array", "null"], "description": "The offers the order accepts, each with the device names a card is matched by as it was queued: own for one of the account's own cards (Windlet.Ui#171). Null for an order by size, an older kind, which is placed no more", "items": { "type": "object", "properties": { "offer": { "type": "string" }, "device_names": { "type": "array", "items": { "type": "string" } } } } } } } },
                      "nodes": { "type": "array", "items": { "type": "object", "properties": {
                        "node_id": { "type": "string" }, "tenant_id": { "type": "string" }, "name": { "type": "string" }, "state": { "type": "string" }, "status": { "type": ["string", "null"] },
                        "holds_key": { "type": "boolean" }, "heard_at": { "type": ["string", "null"], "format": "date-time" }, "idle_since": { "type": ["string", "null"], "format": "date-time", "description": "Since when the market has said the node idle (Windlet.Ui#204): a stretch already told and not ended. Null: not idle." }, "driver": { "type": ["string", "null"] }, "build": { "type": ["string", "null"], "description": "The commit the node was built from, its full sha. Null: the node did not say (one built before it did)." },
                        "devices": { "type": "array" }, "host_memory_bytes": { "type": ["integer", "null"] }, "free_disk_bytes": { "type": ["integer", "null"] }, "image_bound_bytes": { "type": ["integer", "null"] }, "job_network": { "type": "boolean" }, "job_port": { "type": "boolean" }, "job_land": { "type": "boolean" }, "draining": { "type": "boolean", "description": "Draining to upgrade itself (Windlet.Ui#34): nothing is placed on it" }, "held": { "type": "boolean", "description": "Held for a contract below the platform's (Windlet.Ui#34): nothing is placed on it" } } } },
                      "outputs": { "type": "array", "items": { "type": "object", "properties": {
                        "order": { "type": "string" }, "tenant_id": { "type": "string" }, "ended_at": { "type": "string", "format": "date-time" }, "node_id": { "type": ["string", "null"] }, "disk_bytes": { "type": ["integer", "null"] } } } },
                      "settings": { "type": "object", "properties": { "storage_input_seconds": { "type": "integer" }, "storage_output_seconds": { "type": "integer" }, "market_idle_node_seconds": { "type": "integer", "description": "How long a node may be open and up with nothing placed on it before it is said idle; 0: never" }, "market_queue_wait_seconds": { "type": "integer", "description": "How long an order waits for a card, from when it was queued or queued again, before it fails no-node-in-time (Windlet.Ui#278)" } } },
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
                var (outputsRead, outputs) = await market.TryGetPendingOutputOrdersAsync();
                var (settingsRead, set) = await reader.TryGetPlatformSettingsAsync();
                if (!ordersRead || !nodesRead || !pulseRead || !outputsRead || !settingsRead) return QueryResult.Unavailable("UNAVAILABLE", "The market could not be read; try again in a moment.");
                return QueryResult.Ok(new
                {
                    orders = orders.Select(o => Order(o, nodes)).ToArray(),
                    nodes = nodes.Select(Node).ToArray(),
                    telemetry = new { pulse_at = pulse?.PulseAt, caught_up = pulse?.CaughtUp == true },
                    outputs = outputs.Select(o => new { order = o.Id, tenant_id = o.AccountId, ended_at = o.EndedAt, node_id = o.NodeId, disk_bytes = o.DiskBytes }).ToArray(),
                    settings = new
                    {
                        storage_input_seconds = PlatformSettings.Value(set, PlatformSettings.StorageInputSeconds),
                        storage_output_seconds = PlatformSettings.Value(set, PlatformSettings.StorageOutputSeconds),
                        market_idle_node_seconds = PlatformSettings.Value(set, PlatformSettings.MarketIdleNodeSeconds),
                        market_queue_wait_seconds = PlatformSettings.Value(set, PlatformSettings.MarketQueueWaitSeconds)
                    }
                });
            },
            Scope: QueryLanes.Platform));
    }

    private static object Order(Order o, IReadOnlyList<NodeRecord> nodes) => new
    {
        order = o.Id, tenant_id = o.AccountId, queued_at = o.QueuedAt, deadline_seconds = o.DeadlineSeconds, memory_bytes = o.MemoryBytes,
        compute_api = o.ComputeApi, compute_version = o.ComputeVersion, host_memory_bytes = o.HostMemoryBytes, disk_bytes = o.DiskBytes, image_bytes = Placement.ImageNeedBytes(o, nodes), network = o.Network, port = o.Port, land = o.Land, placed_at = o.PlacedAt, node_id = o.NodeId, device = o.Device, started_at = o.StartedAt,
        stopping_since = o.StoppingSince, attempt = o.Attempt, requeued_at = o.RequeuedAt, held_to = o.HeldToNode,
        tried_nodes = o.Attempts.Select(a => a.NodeId).OfType<string>().Distinct().ToArray(),
        accepted = o.Asked is null ? null : o.Accepted.Select(a => new { offer = a.Offer, device_names = a.DeviceNames ?? [] }).ToArray()
    };

    private static object Node(NodeRecord n) => new
    {
        node_id = n.Id, tenant_id = n.AccountId, name = n.Name, state = n.State, status = n.Status, holds_key = n.KeyHash is not null, heard_at = n.ObservedAt, idle_since = n.IdleSince,
        driver = n.Driver, build = n.Build, devices = n.Devices.DeepClone(), host_memory_bytes = n.HostMemoryBytes, free_disk_bytes = n.FreeDiskBytes, image_bound_bytes = n.ImageBoundBytes, job_network = n.JobNetwork, job_port = n.JobPort, job_land = n.JobLand, draining = n.Draining, held = NodeContract.Held(n)
    };
}
