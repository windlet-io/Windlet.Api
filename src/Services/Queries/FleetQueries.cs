using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// The admin lane's reads of the nodes (spec#129): every node, the fleet's and those registered on an account, with where it is
/// on the market, whether it is heard, its hardware as it last reported it and the orders on it. The hardware is the
/// administrator's to read: no account's lane serves it here.
/// </summary>
public static class FleetQueries
{
    private const string FleetNodeSchema = """
        { "type": "object", "required": ["name", "account", "state"], "properties": {
            "name": { "type": "string" }, "account": { "type": "string" }, "fleet": { "type": "boolean" },
            "status": { "type": ["string", "null"], "description": "onboarding | onboarded | open | closed | retired; null for a node registered on an account, on the market until closed" },
            "state": { "type": "string", "description": "registered (not heard yet) | up | lost" },
            "on_market": { "type": "boolean" }, "holds_key": { "type": "boolean" },
            "expires_at": { "type": ["string", "null"], "format": "date-time", "description": "while onboarding: when its startup script stops working" },
            "registered_at": { "type": "string", "format": "date-time" }, "onboarded_at": { "type": ["string", "null"], "format": "date-time" },
            "retired_at": { "type": ["string", "null"], "format": "date-time" }, "observed_at": { "type": ["string", "null"], "format": "date-time" },
            "driver": { "type": ["string", "null"] }, "host_memory_bytes": { "type": ["integer", "null"] }, "devices": { "type": "array" } } }
        """;

    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-fleet",
            Version: "1.0",
            Description: "Every node: the fleet's (onboarded by an administrator) and those registered on an account, each with its account, its status on the market (onboarding, onboarded, open, closed, retired; none for a node registered on an account, which is on the market until closed), whether it is heard (state up or lost), whether it holds a key, and its hardware as it last reported it. Takes no parameters.",
            ParametersSchema: $$"""
                {
                  "description": "Every node. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": { "type": "object", "required": ["nodes"], "properties": { "nodes": { "type": "array", "items": {{FleetNodeSchema}} } } }
                }
                """,
            Execute: async (_, _) =>
            {
                var (read, nodes) = await market.TryGetAllNodesAsync();
                if (!read) return QueryResult.Unavailable("UNAVAILABLE", "The nodes could not be read; try again in a moment.");
                return QueryResult.Ok(new { nodes = nodes.OrderBy(n => n.AccountId != settings.FleetTenantId).ThenBy(n => n.Name, StringComparer.Ordinal).Select(n => View(n, settings)).ToArray() });
            },
            Scope: QueryLanes.Admin));

        endpoint.Register(new QueryRegistration(
            Schema: "get-fleet-node",
            Version: "1.0",
            Description: "One node by name, as get-fleet shows it, with the orders placed on it (newest first, the ordering account named). Parameters: node, its name; account, only for a node registered on an account (the fleet's when left out).",
            ParametersSchema: $$"""
                {
                  "description": "One node and the orders on it.",
                  "parameters": { "type": "object", "required": ["node"], "properties": { "node": { "type": "string", "maxLength": 64 }, "account": { "type": "string", "maxLength": 64 } }, "additionalProperties": false },
                  "response": { "type": "object", "required": ["node", "orders"], "properties": { "node": {{FleetNodeSchema}}, "orders": { "type": "array" } } }
                }
                """,
            Execute: async (_, p) =>
            {
                var name = QueryParameters.Get(p, "node");
                if (name is null) return QueryResult.Error("INVALID_PARAMETER", "node is required: the node's name (get-fleet lists them).");
                var account = QueryParameters.Get(p, "account") ?? settings.FleetTenantId;
                var (read, node) = await market.TryGetNodeAsync(account, name, withReadings: true);
                if (!read) return QueryResult.Unavailable("UNAVAILABLE", "The node could not be read; try again in a moment.");
                if (node is null) return QueryResult.Missing("NODE_NOT_FOUND", $"No node '{name}' on account {account}. get-fleet lists every node with its account.");
                var (ordersRead, orders) = await market.TryGetOrdersOnNodeAsync(node.Id, 200);
                if (!ordersRead) return QueryResult.Unavailable("UNAVAILABLE", "The node's orders could not be read; try again in a moment.");
                return QueryResult.Ok(new
                {
                    node = View(node, settings),
                    orders = orders.Select(o => new
                    {
                        order = o.Id, account = o.AccountId, size = o.Size, phase = o.Phase, device = o.Device, queued_at = o.QueuedAt, started_at = o.StartedAt,
                        ended_at = o.EndedAt, outcome = o.Outcome, reason = o.Reason
                    }).ToArray()
                });
            },
            Scope: QueryLanes.Admin));
    }

    private static object View(NodeRecord n, AppSettings settings) => new
    {
        name = n.Name,
        account = n.AccountId,
        fleet = string.Equals(n.AccountId, settings.FleetTenantId, StringComparison.Ordinal),
        status = n.Status,
        state = n.State,
        on_market = n.OnMarket,
        holds_key = n.KeyHash is not null,
        expires_at = n.Status == NodeStatuses.Onboarding ? n.ExpiresAt : null,
        registered_at = n.RegisteredAt,
        onboarded_at = n.OnboardedAt,
        retired_at = n.RetiredAt,
        observed_at = n.ObservedAt,
        driver = n.Driver,
        host_memory_bytes = n.HostMemoryBytes,
        devices = n.Devices.DeepClone()
    };
}
