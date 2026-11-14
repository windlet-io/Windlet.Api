using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// What Windlet.Gateway reads with the platform's credential (spec#211): the node a caller's key may reach an order on, and whose a tunnel's
/// key is. A key is asked by its hash and never leaves here otherwise. An order that does not exist and one the key does not open answer the
/// same 404, so a stranger learns nothing of either; a store that cannot be read is a 503, on which the gateway fails shut.
/// </summary>
public static class GatewayQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market, IDataReader reader, KeyUses keyUses, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-gateway-route",
            Version: "1.0",
            Description: "The node that answers an order's port for a caller: 200 with the order, its node and how much the order may carry, while the order's job runs on a node and the caller holds either a key, sent as its key_hash, that is the order's account's or that of a person in its workspace, or an order token issue-order-token gave for this order, sent whole as token, that has not expired; 404 for anything else. A key never reads as a token, nor a token as a key. The gateway's own read.",
            ParametersSchema: """
                {
                  "description": "Where an order's traffic goes, for one caller's key or order token.",
                  "parameters": {
                    "type": "object",
                    "required": ["order"],
                    "oneOf": [{ "required": ["key_hash"] }, { "required": ["token"] }],
                    "properties": {
                      "order": { "type": "string", "pattern": "^[a-z0-9-]{1,63}$", "description": "The host name's first label, which may be no order at all" },
                      "key_hash": { "type": "string", "pattern": "^[a-f0-9]{64}$", "description": "The SHA-256 of the caller's key, in lowercase hex. Send this or token, never both" },
                      "token": { "type": "string", "pattern": "^wot_[A-Za-z0-9_-]+\\.[A-Za-z0-9_-]+$", "maxLength": 1024, "description": "The caller's order token, whole, as issue-order-token answered it: wot_ and what follows. Send this or key_hash, never both" }
                    },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["order", "node", "relay_gib"],
                    "properties": {
                      "order": { "type": "string" },
                      "node": { "type": "string", "description": "The node's id, whose tunnel carries the order's traffic" },
                      "relay_gib": { "type": "integer", "description": "How much the order may carry, both directions counted: jobs.relay_gib_per_order" }
                    }
                  }
                }
                """,
            Execute: async (caller, p) =>
            {
                var (read, order) = await market.TryGetOrderAsync(QueryParameters.Get(p, "order")!);
                if (!read) return Unread();
                if (order is not { Port: not null, Phase: OrderPhases.Running, NodeId: { } node }) return No();
                if (QueryParameters.Get(p, "token") is { } token)
                {
                    if (!OrderTokens.TryRead(token, settings.BestAuth.TokenSigningSecret, DateTimeOffset.UtcNow, out var account, out var tokenOrder)
                        || !string.Equals(tokenOrder, order.Id, StringComparison.Ordinal) || !string.Equals(account, order.AccountId, StringComparison.Ordinal))
                        return No();
                    return await RouteAsync(reader, order.Id, node);
                }
                var hash = QueryParameters.Get(p, "key_hash")!;
                if (await reader.TryValidateApiKeyAsync(order.AccountId, hash))
                    _ = keyUses.Note(order.AccountId, hash);
                else
                {
                    var (found, person, role) = await WorkspaceAccess.KeyInWorkspaceAsync(reader, order.AccountId, hash);
                    if (!found) return Unread();
                    if (role is null) return No();
                    if (person is not null) _ = keyUses.Note(person, hash);
                }
                return await RouteAsync(reader, order.Id, node);
            },
            Scope: QueryLanes.Platform));

        endpoint.Register(new QueryRegistration(
            Schema: "get-gateway-node",
            Version: "1.0",
            Description: "The node a tunnel's key belongs to: 200 with its id, 404 when the key is no node's. The gateway's own read.",
            ParametersSchema: """
                {
                  "description": "Whose tunnel this is.",
                  "parameters": {
                    "type": "object",
                    "required": ["key_hash"],
                    "properties": { "key_hash": { "type": "string", "pattern": "^[a-f0-9]{64}$", "description": "The SHA-256 of the node's key, in lowercase hex" } },
                    "additionalProperties": false
                  },
                  "response": { "type": "object", "required": ["node"], "properties": { "node": { "type": "string" } } }
                }
                """,
            Execute: async (_, p) =>
            {
                var (read, node) = await market.TryFindNodeByKeyHashAsync(QueryParameters.Get(p, "key_hash")!);
                if (!read) return Unread();
                return node is null ? No() : QueryResult.Ok(new { node = node.Id });
            },
            Scope: QueryLanes.Platform));
    }

    private static async Task<QueryResult> RouteAsync(IDataReader reader, string order, string node)
    {
        var (settingsRead, set) = await reader.TryGetPlatformSettingsAsync();
        if (!settingsRead) return Unread();
        return QueryResult.Ok(new { order, node, relay_gib = PlatformSettings.Value(set, PlatformSettings.JobsRelayGibPerOrder) });
    }

    private static QueryResult No() => QueryResult.Missing("NOT_FOUND", "Nothing here for this key.");

    private static QueryResult Unread() => QueryResult.Unavailable("UNAVAILABLE", "The store could not be read; try again.");
}
