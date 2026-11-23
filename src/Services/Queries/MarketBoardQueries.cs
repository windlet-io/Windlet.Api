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
    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market, Menu menu, IDataReader reader)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-market-board",
            Version: "1.0",
            Description: "The market as its process manager decides on it: every account's live orders (oldest first) with their floors (host_memory_bytes null when the size has none), where each is placed and since when it is running or asked to stop; every node with its state, its status on the market (onboarding, onboarded, open, closed, retired; null for a node registered on an account, placed on until closed), whether it holds a key, when it was last heard, its build (the commit it was built from; null when its readings said none), its latest devices, the host memory its jobs share (null when its readings said none); and the telemetry's pulse (when it last said it was current, and whether it had read every reading by then). Each order carries the disk its size gives it (disk_bytes), its image's layers as the platform's registry holds them (image_bytes, null for an image elsewhere), when it was placed (placed_at), its attempt, when it was queued again after a node failed it (requeued_at: its deadline counts from there; null on the first attempt) and the nodes that failed it (tried_nodes, never placed on again), and for an order by an offer or a filter the offers it accepts with their prices and device names (accepted: placed only on a card one of them names, the cheapest first, sent as place-job's Offer; null for an order by size); each node the free disk its latest readings said (free_disk_bytes, null when they said none) and the most an order's image may take on it (image_bound_bytes, null when it set no bound: no order is placed on a node whose bound is under its image_bytes); outputs are the orders whose output is still pending (the order that ended after it started, with when it ended, the node that kept its disk and the disk), which market-pm fails past its bound; settings are the storage windows market-pm holds orders to (storage_input_seconds, storage_output_seconds) and whether a node takes only its own account's orders (market_own_nodes_only, spec#290: then an order is placed only on a node whose tenant_id is the order's) and how long a node may be open and up with nothing placed on it before market-pm tells it idle (market_idle_node_seconds, spec#333; 0: never), the platform's settings; a node's idle_since is the idle stretch already told and not ended, which market-pm tells no second time. Platform only. Takes no parameters.",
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
                        "compute_version": { "type": ["string", "null"] }, "host_memory_bytes": { "type": ["integer", "null"] }, "disk_bytes": { "type": ["integer", "null"] }, "image_bytes": { "type": ["integer", "null"] }, "image_room_floor_bytes": { "type": ["integer", "null"], "description": "The least image a node must pull to be given it (spec#287); null: none" }, "download_floor_bytes_per_second": { "type": ["integer", "null"], "description": "The least speed its node's link must have measured, bytes a second (spec#287); null: none" }, "network": { "type": ["string", "null"] }, "port": { "type": ["integer", "null"] }, "land": { "type": "boolean" }, "placed_at": { "type": ["string", "null"], "format": "date-time" }, "node_id": { "type": ["string", "null"] }, "device": { "type": ["string", "null"] },
                        "started_at": { "type": ["string", "null"], "format": "date-time" }, "stopping_since": { "type": ["string", "null"], "format": "date-time" },
                        "attempt": { "type": "integer" }, "requeued_at": { "type": ["string", "null"], "format": "date-time" }, "tried_nodes": { "type": "array", "items": { "type": "string" } },
                        "accepted": { "type": ["array", "null"], "description": "An order by an offer or a filter (spec#253): the offers it accepts, each at its price as the order was queued and with the device names a card is matched by then; null for an order by size", "items": { "type": "object", "properties": { "offer": { "type": "string" }, "price_per_second": { "type": "number" }, "device_names": { "type": "array", "items": { "type": "string" } } } } } } } },
                      "nodes": { "type": "array", "items": { "type": "object", "properties": {
                        "node_id": { "type": "string" }, "tenant_id": { "type": "string" }, "name": { "type": "string" }, "state": { "type": "string" }, "status": { "type": ["string", "null"] },
                        "holds_key": { "type": "boolean" }, "heard_at": { "type": ["string", "null"], "format": "date-time" }, "idle_since": { "type": ["string", "null"], "format": "date-time", "description": "Since when the market has said the node idle (spec#333): a stretch already told and not ended. Null: not idle." }, "driver": { "type": ["string", "null"] }, "build": { "type": ["string", "null"], "description": "The commit the node was built from, its full sha. Null: the node did not say (one built before it did)." },
                        "devices": { "type": "array" }, "host_memory_bytes": { "type": ["integer", "null"] }, "free_disk_bytes": { "type": ["integer", "null"] }, "image_bound_bytes": { "type": ["integer", "null"] }, "image_room_bytes": { "type": ["integer", "null"] }, "download_bytes_per_second": { "type": ["integer", "null"] }, "job_network": { "type": "boolean" }, "job_port": { "type": "boolean" }, "job_land": { "type": "boolean" }, "draining": { "type": "boolean", "description": "Draining to upgrade itself (spec#134): nothing is placed on it" }, "held": { "type": "boolean", "description": "Held for a contract below the platform's (spec#134): nothing is placed on it" } } } },
                      "outputs": { "type": "array", "items": { "type": "object", "properties": {
                        "order": { "type": "string" }, "tenant_id": { "type": "string" }, "ended_at": { "type": "string", "format": "date-time" }, "node_id": { "type": ["string", "null"] }, "disk_bytes": { "type": ["integer", "null"] } } } },
                      "settings": { "type": "object", "properties": { "storage_input_seconds": { "type": "integer" }, "storage_output_seconds": { "type": "integer" }, "market_own_nodes_only": { "type": "boolean" }, "market_idle_node_seconds": { "type": "integer", "description": "How long a node may be open and up with nothing placed on it before it is said idle; 0: never" } } },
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
                    orders = orders.Select(Order).ToArray(),
                    nodes = nodes.Select(n => Node(n, menu)).ToArray(),
                    telemetry = new { pulse_at = pulse?.PulseAt, caught_up = pulse?.CaughtUp == true },
                    outputs = outputs.Select(o => new { order = o.Id, tenant_id = o.AccountId, ended_at = o.EndedAt, node_id = o.NodeId, disk_bytes = o.DiskBytes }).ToArray(),
                    settings = new
                    {
                        storage_input_seconds = PlatformSettings.Value(set, PlatformSettings.StorageInputSeconds),
                        storage_output_seconds = PlatformSettings.Value(set, PlatformSettings.StorageOutputSeconds),
                        market_own_nodes_only = PlatformSettings.OwnNodesOnly(set),
                        market_idle_node_seconds = PlatformSettings.Value(set, PlatformSettings.MarketIdleNodeSeconds)
                    }
                });
            },
            Scope: QueryLanes.Platform));
    }

    private static object Order(Order o) => new
    {
        order = o.Id, tenant_id = o.AccountId, queued_at = o.QueuedAt, deadline_seconds = o.DeadlineSeconds, memory_bytes = o.MemoryBytes,
        compute_api = o.ComputeApi, compute_version = o.ComputeVersion, host_memory_bytes = o.HostMemoryBytes, disk_bytes = o.DiskBytes, image_bytes = o.ImageBytes, image_room_floor_bytes = o.ImageRoomFloorBytes, download_floor_bytes_per_second = o.DownloadFloorBytesPerSecond, network = o.Network, port = o.Port, land = o.Land, placed_at = o.PlacedAt, node_id = o.NodeId, device = o.Device, started_at = o.StartedAt,
        stopping_since = o.StoppingSince, attempt = o.Attempt, requeued_at = o.RequeuedAt,
        tried_nodes = o.Attempts.Select(a => a.NodeId).OfType<string>().Distinct().ToArray(),
        accepted = o.Asked is null ? null : o.Accepted.Select(a => new { offer = a.Offer, price_per_second = a.PricePerSecond, device_names = a.DeviceNames ?? [] }).ToArray()
    };

    private static object Node(NodeRecord n, Menu menu) => new
    {
        node_id = n.Id, tenant_id = n.AccountId, name = n.Name, state = n.State, status = n.Status, holds_key = n.KeyHash is not null, heard_at = n.ObservedAt, idle_since = n.IdleSince,
        driver = n.Driver, build = n.Build, devices = n.Devices.DeepClone(), host_memory_bytes = n.HostMemoryBytes, free_disk_bytes = n.FreeDiskBytes, image_bound_bytes = n.ImageBoundBytes, image_room_bytes = n.ImageRoomBytes, download_bytes_per_second = n.DownloadBytesPerSecond, job_network = n.JobNetwork, job_port = n.JobPort, job_land = n.JobLand, draining = n.Draining, held = NodeContract.Held(n)
    };
}
