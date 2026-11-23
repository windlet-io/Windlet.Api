using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// The admin lane's reads of the nodes (spec#129): every node, the fleet's and those registered on an account, with where it is
/// on the market, whether it is heard, its hardware as it last reported it and the orders on it. The hardware is the
/// administrator's to read: no account's lane serves it here. An order's args, an email and a key's hash are on no answer.
/// </summary>
public static class FleetQueries
{
    /// <summary>The newest orders of a node its jobs list reads, whatever their phase, besides every one still live; <c>jobs_truncated</c> says when an ended order is left out.</summary>
    public const int RecentJobs = 200;

    private const string OrderSchema = """
        { "type": "object", "properties": {
          "order": { "type": "string" }, "account": { "type": "string" }, "size": { "type": ["string", "null"], "description": "The size it was ordered by; null for an order by an offer or a filter" }, "asked": { "type": ["string", "null"], "description": "The offer or filter an order by one asked for (spec#252); null for an order by size" }, "phase": { "type": "string", "enum": ["queued", "pulling", "running"] },
          "device": { "type": ["string", "null"] }, "started_at": { "type": ["string", "null"], "format": "date-time" } } }
        """;

    internal const string FleetNodeSchema = $$"""
        { "type": "object", "required": ["node_id", "name", "account", "state"], "properties": {
            "node_id": { "type": "string" }, "name": { "type": "string" }, "account": { "type": "string" }, "fleet": { "type": "boolean" },
            "owner": { "type": "object", "properties": { "kind": { "type": "string", "enum": ["fleet", "hosted"] }, "account": { "type": "string" } } },
            "status": { "type": ["string", "null"], "description": "onboarding | onboarded | open | closed | retired; null for a node registered on an account, on the market until closed" },
            "state": { "type": "string", "description": "registered (not heard yet) | up | lost" },
            "on_market": { "type": "boolean" }, "holds_key": { "type": "boolean" },
            "expires_at": { "type": ["string", "null"], "format": "date-time", "description": "while onboarding: when its startup script stops working" },
            "registered_at": { "type": "string", "format": "date-time" }, "onboarded_at": { "type": ["string", "null"], "format": "date-time" },
            "retired_at": { "type": ["string", "null"], "format": "date-time" }, "idle_since": { "type": ["string", "null"], "format": "date-time", "description": "Since when the node has been idle: open and up with no order placed on it for longer than market.idle_node_seconds (spec#333). Null while it is not." }, "observed_at": { "type": ["string", "null"], "format": "date-time" },
            "driver": { "type": ["string", "null"] }, "build": { "type": ["string", "null"], "description": "The commit the node was built from, its full sha: which build of the node the readings came from. Null: the node did not say (one built before it did)." },
            "host_memory_bytes": { "type": ["integer", "null"] }, "devices": { "type": "array" },
            "download_bytes_per_second": { "type": ["integer", "null"], "description": "How fast the node downloaded from the platform's registry at its last speed test (when it started), in bytes a second. Null: it has not said (its speed test is off or failed, or it was built before it did)." },
            "download_measured_at": { "type": ["string", "null"], "format": "date-time", "description": "When that speed test ended" },
            "link_mbps": { "type": ["integer", "null"], "description": "The nominal speed of the node's network interface, in megabits a second: the ceiling, not what the path gives. Null: the node's system does not say." },
            "free_disk_bytes": { "type": ["integer", "null"], "description": "The room for order disks (/input, /output and /work), as its latest readings said: what a size's disk_bytes is held to, less what the orders on it hold. It need say nothing of images, which the engine may pull to a disk of its own: image_room_bytes says that. Null: the node did not say (one built before it did), and no size's disk is checked on it." },
            "job_land": { "type": "boolean", "description": "Whether the node takes what a job moves into /land as it runs, as its latest readings said" },
            "job_network": { "type": "boolean", "description": "Whether the node offers an order a network, as its latest readings said (its WINDLET_JOB_NETWORK, on an engine that holds it closed): an order with Network sites goes only to a node that does" },
            "job_port": { "type": "boolean", "description": "Whether the node offers an order a port, as its latest readings said, which it says while it holds its tunnel to the gateway: an order with Port goes only to a node that does" },
            "draining": { "type": "boolean", "description": "Whether the node is draining to upgrade itself, as its latest readings said (spec#134): no new order is placed on it, the ones it runs run to their end" },
            "contract": { "type": ["integer", "null"], "description": "The node's contract its latest readings spoke (spec#134): 1 for a build that names none but its build, 0 for one that names neither. Null before its first readings." },
            "held": { "type": ["string", "null"], "description": "Why no order is placed on the node, in words its owner acts on: its build speaks a contract below the two the platform serves, so it waits for its owner to run the install command again. Null while it is served." },
            "failed_build": { "type": ["string", "null"], "description": "The last build the node's installer put back because it did not come up with its readings accepted, as its latest readings said (spec#134); the node never upgrades itself to it again, though the install command run by hand does not ask, and it stays named once the node has moved on to a later build. Null: none." },
            "image_room_bytes": { "type": ["integer", "null"], "description": "The room left for images on the disk the node's container engine pulls to, as its latest readings said, once its disk floor is taken off: what an image may still grow into before the node gives its pull up. An image takes more unpacked than its layers. Null: the node did not say (one built before it did)." },
            "image_bound_bytes": { "type": ["integer", "null"], "description": "The most an order's image may take on the node, as its latest readings said (its WINDLET_IMAGE_BOUND): an order whose image's layers are larger is never placed on it, and a pull that grows past it on the node is given up. Null: the node set no bound, or did not say (one built before it did)." },
            "sizes": {{AccountQueries.SizesSchema}},
            "floors": {{AccountQueries.FloorsSchema}},
            "orders": { "type": "array", "items": {{OrderSchema}}, "description": "the orders placed on it and not ended" } } }
        """;

    private static QueryResult Unreadable() => QueryResult.Unavailable("UNAVAILABLE", "The fleet could not be read; try again in a moment.");

    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market, Menu menu, IDataReader reader, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-fleet",
            Version: "1.0",
            Description: "Every node: the fleet's (onboarded by an administrator) and those registered on an account, each with its id, its owner (kind fleet, or hosted with the host's account), its account, its status on the market (onboarding, onboarded, open, closed, retired; none for a node registered on an account, which is on the market until closed), whether it is heard (state up or lost), whether it holds a key, its build (the commit it was built from, as its readings said; null when they did not), its link (how fast it downloaded from the platform's registry at its last speed test and when, and its network interface's nominal speed; null when it did not say), its hardware as it last reported it (a MIG card as its instances), its free disk, the sizes each device is sold as and every floor that stops the next size up (device memory, compute, host memory, disk; why a node does not offer a larger size) and the orders on it that are not ended, with the account that ordered each, its size, its phase (queued once placed, then pulling and running) and the device it holds. Takes no parameters.",
            ParametersSchema: $$"""
                {
                  "description": "Every node. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": { "type": "object", "required": ["nodes"], "properties": { "nodes": { "type": "array", "items": {{FleetNodeSchema}} } } }
                }
                """,
            Execute: async (_, _) =>
            {
                var (nodesRead, nodes) = await market.TryGetAllNodesAsync();
                var (ordersRead, orders) = await market.TryGetLivePlacedOrdersAsync();
                var (settingsRead, set) = await reader.TryGetPlatformSettingsAsync();
                if (!nodesRead || !ordersRead || !settingsRead) return Unreadable();
                var sized = menu.SetBy(set);
                var byNode = orders.GroupBy(o => o.NodeId!).ToDictionary(g => g.Key, g => g.AsEnumerable(), StringComparer.Ordinal);
                return QueryResult.Ok(new
                {
                    nodes = nodes.OrderBy(n => n.AccountId != settings.FleetTenantId).ThenBy(n => n.Name, StringComparer.Ordinal).ThenBy(n => n.Id, StringComparer.Ordinal)
                        .Select(n => View(n, settings, sized, byNode.GetValueOrDefault(n.Id) ?? [])).ToArray()
                });
            },
            Scope: QueryLanes.Admin));

        endpoint.Register(new QueryRegistration(
            Schema: "get-fleet-node",
            Version: "1.0",
            Description: "One node by its id or its name (node=; account=, only for a name of a node registered on an account, the fleet's when left out), as get-fleet shows it with its devices' latest readings, the orders placed on it (newest first, the ordering account named), its jobs (every order not ended, first, then the newest 200 orders of the node, ended ones among them; jobs_truncated is true only when an ended order is left out: order, the account that ordered it, size, phase, device, image, when it was queued, placed, started and ended, its outcome and reason) and its key (its label, when it was issued, when it was last used, when it was revoked; null for a node that never held one). NODE_NOT_FOUND for a node there is none of.",
            ParametersSchema: $$"""
                {
                  "description": "One node and the orders on it.",
                  "parameters": {
                    "type": "object",
                    "required": ["node"],
                    "properties": {
                      "node": { "type": "string", "maxLength": 64, "description": "The node's id, as get-fleet names it, or its name" },
                      "account": { "type": "string", "maxLength": 64, "description": "The account a node is registered on, when node is its name" }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["node", "orders", "jobs", "jobs_truncated", "key"],
                    "properties": {
                      "node": {{FleetNodeSchema}},
                      "orders": { "type": "array" },
                      "jobs_truncated": { "type": "boolean", "description": "True only when an ended order is left out: jobs lists every live order and the newest 200 orders of the node" },
                      "jobs": { "type": "array", "items": { "type": "object", "properties": {
                        "order": { "type": "string" }, "account": { "type": "string" }, "size": { "type": ["string", "null"], "description": "The size it was ordered by; null for an order by an offer or a filter" }, "asked": { "type": ["string", "null"], "description": "The offer or filter an order by one asked for (spec#252); null for an order by size" }, "phase": { "type": "string" }, "device": { "type": ["string", "null"] },
                        "image": { "type": "string" }, "queued_at": { "type": "string", "format": "date-time" }, "placed_at": { "type": ["string", "null"], "format": "date-time" },
                        "started_at": { "type": ["string", "null"], "format": "date-time" }, "ended_at": { "type": ["string", "null"], "format": "date-time" },
                        "outcome": { "type": ["string", "null"] }, "reason": { "type": ["string", "null"] } } } },
                      "key": { "type": ["object", "null"], "properties": {
                        "label": { "type": "string" }, "created_at": { "type": "string", "format": "date-time" }, "last_used_at": { "type": ["string", "null"], "format": "date-time" },
                        "revoked_at": { "type": ["string", "null"], "format": "date-time" } } }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var name = QueryParameters.Get(p, "node");
                if (name is null) return QueryResult.Error("INVALID_PARAMETER", "node is required: the node's id or name (get-fleet lists them).");
                var account = QueryParameters.Get(p, "account");
                var (read, node) = await market.TryGetNodeByIdAsync(name, withReadings: true);
                if (read && (node is null || account is not null && !string.Equals(node.AccountId, account, StringComparison.Ordinal)))
                    (read, node) = await market.TryGetNodeAsync(account ?? settings.FleetTenantId, name, withReadings: true);
                if (!read) return Unreadable();
                if (node is null) return QueryResult.Missing("NODE_NOT_FOUND", $"No node '{name}' on account {account ?? settings.FleetTenantId}. get-fleet lists every node with its id and account.");
                var (liveRead, live) = await market.TryGetLivePlacedOrdersAsync();
                var (settingsRead, set) = await reader.TryGetPlatformSettingsAsync();
                if (!liveRead || !settingsRead) return Unreadable();
                var onNode = live.Where(o => o.NodeId == node.Id).ToList();
                var (recentRead, recent) = await market.TryGetOrdersOnNodeAsync(node.Id, RecentJobs + onNode.Count + 1);
                if (!recentRead) return Unreadable();
                var jobs = onNode.Concat(recent.Take(RecentJobs).Where(o => onNode.All(l => l.Id != o.Id)))
                    .OrderByDescending(o => o.IsLive).ThenByDescending(o => o.QueuedAt).ThenBy(o => o.Id, StringComparer.Ordinal).ToList();
                return QueryResult.Ok(new
                {
                    node = View(node, settings, menu.SetBy(set), onNode),
                    orders = recent.Take(RecentJobs).Select(o => new
                    {
                        order = o.Id, account = o.AccountId, size = Views.SizeOf(o), asked = o.Asked, phase = o.Phase, device = o.Device, queued_at = o.QueuedAt, started_at = o.StartedAt,
                        ended_at = o.EndedAt, outcome = o.Outcome, reason = o.Reason
                    }).ToArray(),
                    jobs = jobs.Select(Views.FleetJob).ToArray(),
                    jobs_truncated = recent.Skip(RecentJobs).Any(o => onNode.All(l => l.Id != o.Id)),
                    key = Views.FleetKey(node)
                });
            },
            Scope: QueryLanes.Admin));
    }

    private static object View(NodeRecord n, AppSettings settings, Menu menu, IEnumerable<Order> orders) => new
    {
        node_id = n.Id,
        name = n.Name,
        account = n.AccountId,
        fleet = string.Equals(n.AccountId, settings.FleetTenantId, StringComparison.Ordinal),
        owner = string.Equals(n.AccountId.Trim(), settings.FleetTenantId.Trim(), StringComparison.OrdinalIgnoreCase) ? (object)new { kind = "fleet" } : new { kind = "hosted", account = n.AccountId },
        status = n.Status,
        state = n.State,
        on_market = n.OnMarket,
        holds_key = n.KeyHash is not null,
        expires_at = n.Status == NodeStatuses.Onboarding ? n.ExpiresAt : null,
        registered_at = n.RegisteredAt,
        onboarded_at = n.OnboardedAt,
        retired_at = n.RetiredAt,
        idle_since = n.IdleSince,
        observed_at = n.ObservedAt,
        driver = n.Driver,
        build = n.Build,
        host_memory_bytes = n.HostMemoryBytes,
        devices = n.Devices.DeepClone(),
        download_bytes_per_second = n.DownloadBytesPerSecond,
        download_measured_at = n.DownloadMeasuredAt,
        link_mbps = n.LinkMbps,
        free_disk_bytes = n.FreeDiskBytes,
        image_bound_bytes = n.ImageBoundBytes,
        image_room_bytes = n.ImageRoomBytes,
        draining = n.Draining,
        job_network = n.JobNetwork,
        job_port = n.JobPort,
        job_land = n.JobLand,
        contract = n.ObservedAt is null ? (int?)null : NodeContract.Of(n.Contract, n.Build),
        held = NodeContract.Why(n),
        failed_build = n.FailedBuild,
        sizes = Views.Sizes(n, menu, [.. orders.Where(o => o.IsLive && o.NodeId == n.Id)]),
        floors = Views.Floors(n, menu, [.. orders.Where(o => o.IsLive && o.NodeId == n.Id)]),
        orders = orders.OrderBy(o => o.QueuedAt).ThenBy(o => o.Id, StringComparer.Ordinal)
            .Select(o => new { order = o.Id, account = o.AccountId, size = Views.SizeOf(o), asked = o.Asked, phase = o.Phase, device = o.Device, started_at = o.StartedAt }).ToArray()
    };
}
