using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// The platform's settings on the admin lane (behavioralstate/spec#148): every setting of the catalogue with the value it holds,
/// its default, its bounds, and who set it and when. Read with an administrator's session or admin key; an account's credential
/// never sees them, and reads what concerns it where it applies (the registry quota on get-registry).
/// </summary>
public static class SettingsQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-platform-settings",
            Version: "1.0",
            Description: "The platform's settings: what it allows every account, in place of configuration. Each with its name, what it governs, its unit, the value it holds now, its default (held until an administrator sets one), the minimum and maximum set-platform-setting takes, and who set it and when (set_by_self: you). Change one with set-platform-setting. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The platform's settings. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["settings"],
                    "properties": {
                      "settings": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["name", "label", "description", "type", "unit", "value", "default", "minimum", "maximum", "is_default", "set_by", "set_by_self", "set_at"],
                          "properties": {
                            "name": { "type": "string", "description": "The setting, as set-platform-setting's Name takes it" },
                            "label": { "type": "string", "description": "The setting in a few words, for a person" },
                            "description": { "type": "string", "description": "What the setting governs and where an account meets it" },
                            "type": { "type": "string", "enum": ["integer"] },
                            "unit": { "type": "string", "description": "The unit of value, default, minimum and maximum (bytes for the registry quota)" },
                            "value": { "type": "integer", "description": "The value it holds now" },
                            "default": { "type": "integer", "description": "The value it holds while no administrator has set one" },
                            "minimum": { "type": "integer" },
                            "maximum": { "type": "integer" },
                            "is_default": { "type": "boolean", "description": "True while no administrator has set it" },
                            "set_by": { "type": ["string", "null"], "description": "Who set it last: an administrator's id, or platform when the platform's own credential did; null while it is the default" },
                            "set_by_self": { "type": "boolean", "description": "Whether that administrator is you" },
                            "set_at": { "type": ["string", "null"], "format": "date-time" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var caller = QueryParameters.Get(p, QueryEndpoint.AdminParameter);
                var (ok, set) = await reader.TryGetPlatformSettingsAsync();
                if (!ok) return QueryResult.Unavailable("UNAVAILABLE", "The platform's settings could not be read; try again in a moment.");
                return QueryResult.Ok(new
                {
                    settings = PlatformSettings.All.Select(d =>
                    {
                        var held = set.FirstOrDefault(s => s.Name == d.Name);
                        var value = d.ValueOf(held);
                        var isDefault = held is null || value.ToString(System.Globalization.CultureInfo.InvariantCulture) != held.Value;
                        return new
                        {
                            name = d.Name,
                            label = d.Label,
                            description = d.Description,
                            type = "integer",
                            unit = d.Unit,
                            value,
                            @default = d.Default,
                            minimum = d.Minimum,
                            maximum = d.Maximum,
                            is_default = isDefault,
                            set_by = isDefault ? null : held!.SenderId,
                            set_by_self = !isDefault && caller is not null && held!.SenderKind == CommandSender.Admin && string.Equals(held.SenderId, caller, StringComparison.Ordinal),
                            set_at = isDefault ? null : held!.SetAt
                        };
                    }).ToArray()
                });
            },
            Scope: QueryLanes.Admin));

        endpoint.Register(new QueryRegistration(
            Schema: "get-settings",
            Version: "1.0",
            Description: "The account's own settings: how it behaves, chosen by its person (spec#148). Each with its name, what it governs, the values it takes, the value it holds now, its default (held until the account sets one), and who set it and when. Change one with set-setting. node.upgrades says how the nodes this account hosts move to a newer build: manual (the default) or automatic. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "The account's own settings. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["settings"],
                    "properties": {
                      "settings": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["name", "label", "description", "values", "value", "default", "is_default", "set_by", "set_at"],
                          "properties": {
                            "name": { "type": "string", "description": "The setting, as set-setting's Name takes it" },
                            "label": { "type": "string", "description": "The setting in a few words, for a person" },
                            "description": { "type": "string", "description": "What the setting governs and what each value does" },
                            "values": { "type": "array", "items": { "type": "string" }, "description": "The values set-setting takes for it" },
                            "value": { "type": "string", "description": "The value it holds now" },
                            "default": { "type": "string", "description": "The value it holds while the account has not set one" },
                            "is_default": { "type": "boolean", "description": "True while the account has not set it" },
                            "set_by": { "type": ["string", "null"], "description": "Who set it last: the account's id when its person or agent did; null while it is the default" },
                            "set_at": { "type": ["string", "null"], "format": "date-time" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (tenant, _) =>
            {
                var (ok, set) = await reader.TryGetTenantSettingsAsync(tenant);
                if (!ok) return QueryResult.Unavailable("UNAVAILABLE", "The account's settings could not be read; try again in a moment.");
                return QueryResult.Ok(new
                {
                    settings = TenantSettings.All.Select(d =>
                    {
                        var held = set.FirstOrDefault(s => s.Name == d.Name);
                        var value = d.ValueOf(held);
                        var isDefault = held is null || held.Value != value;
                        return new
                        {
                            name = d.Name,
                            label = d.Label,
                            description = d.Description,
                            values = d.Values,
                            value,
                            @default = d.Default,
                            is_default = isDefault,
                            set_by = isDefault ? null : held!.SenderId,
                            set_at = isDefault ? null : held!.SetAt
                        };
                    }).ToArray()
                });
            }));
    }
}
