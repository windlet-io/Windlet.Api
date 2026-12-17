using Windlet.Contracts;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>A node's settings as its account reads them (Windlet.Ui#154): what each one means, what the node runs on, what the account set, and what the node made of it.</summary>
public static class NodeSettingsQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IMarketStore market)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-node-settings",
            Version: "1.0",
            Description: "USE THIS TO SEE OR BEFORE CHANGING HOW A NODE OF THE ACCOUNT RUNS JOBS: its image limit, its disk floor, networks and ports for jobs, memory and cores for jobs, how it shares the card with its owner, and how it reports. Each setting has its name, the group it is read in, what it means, its unit and bounds, value (what the node runs on now), set (what the account set, null while the machine's own holds), pinned (the machine's owner has kept it off the platform) and refused (why the node would not take what was set). set-node-setting changes one. takes_settings false: the node's build takes none from the platform, and its owner upgrades it by running the install command. waiting true: the node holds a change until its orders end.",
            ParametersSchema: """
                {
                  "description": "One node's settings.",
                  "parameters": { "type": "object", "required": ["node"], "properties": { "node": { "type": "string", "maxLength": 64, "description": "The node's name, as get-nodes lists it" } }, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["node", "takes_settings", "waiting", "groups", "settings"],
                    "properties": {
                      "node": { "type": "string" },
                      "takes_settings": { "type": "boolean", "description": "False while the node has said nothing of its settings since it last started, or its build takes none: value is null then" },
                      "waiting": { "type": "boolean", "description": "True while a change the node accepted waits for its orders to end: it restarts once it runs none" },
                      "groups": { "type": "array", "items": { "type": "string" }, "description": "The groups, in the order they are read" },
                      "settings": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["name", "group", "label", "description", "unit", "minimum", "maximum", "value", "set", "pinned", "refused"],
                          "properties": {
                            "name": { "type": "string", "description": "As set-node-setting's Name takes it" },
                            "group": { "type": "string" },
                            "label": { "type": "string", "description": "The setting in a few words, for a person" },
                            "description": { "type": "string" },
                            "unit": { "type": "string", "description": "The unit of value, set, minimum and maximum; flag: 1 is on and 0 is off" },
                            "minimum": { "type": "integer" },
                            "maximum": { "type": "integer" },
                            "value": { "type": ["integer", "null"], "description": "What the node runs on now, as its latest readings said; null when it said nothing of this one" },
                            "set": { "type": ["integer", "null"], "description": "What the account set; null while the machine's own holds" },
                            "pinned": { "type": "boolean", "description": "The machine's owner named it in WINDLET_PINNED (WINDLET_NODE_MEMBER_PINNED on a contract 3 node): set-node-setting refuses it" },
                            "refused": { "type": ["string", "null"], "description": "Why the node would not take what was set, in its words, and what to do; the node goes on with the value it has" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var name = QueryParameters.Get(p, "node");
                if (name is null) return QueryResult.Error("INVALID_PARAMETER", "node is required: its name, as get-nodes lists it.");
                var (read, node) = await market.TryGetNodeAsync(tenant, name, withReadings: true);
                if (!read || node?.Settings is null && node is not null) return QueryResult.Unavailable("UNAVAILABLE", "The node's settings could not be read; try again in a moment.");
                if (node is null) return QueryResult.Missing("NODE_NOT_FOUND", $"No node '{name}' on this account. get-nodes lists them.");
                var said = NodeSettings.SaidBy(node);
                return QueryResult.Ok(new
                {
                    node = node.Name,
                    takes_settings = said is not null,
                    waiting = said?.Waiting == true,
                    groups = NodeSettings.Groups,
                    settings = NodeSettings.All.Select(s => new
                    {
                        name = s.Name,
                        group = s.Group,
                        label = s.Label,
                        description = s.Description,
                        unit = s.Unit,
                        minimum = s.Minimum,
                        maximum = s.Maximum,
                        value = said is not null && said.Values.TryGetValue(s.Key, out var value) ? value : (long?)null,
                        set = node.Settings!.TryGetValue(s.Name, out var chosen) ? chosen : (long?)null,
                        pinned = said?.Pinned.Contains(s.Key) == true,
                        refused = said is not null && said.Refused.TryGetValue(s.Key, out var why) ? why : null
                    }).ToArray()
                });
            }));
    }
}
