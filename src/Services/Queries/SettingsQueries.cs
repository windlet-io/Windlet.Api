using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services.Console;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// The platform's settings on the admin lane (behavioralstate/spec#148): every setting of the catalogue with the value it holds,
/// its default, its bounds, and who set it and when. Read with an administrator's session or admin key; an account's credential
/// never sees them, and reads what concerns it where it applies (the registry quota on get-registry).
/// </summary>
public static class SettingsQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-platform-settings",
            Version: "1.0",
            Description: "The platform's settings: what it allows every account, in place of configuration. Each with its name, the category it is read in, what it governs, its unit, the value it holds now, its default (held until an administrator sets one), the minimum and maximum set-platform-setting takes, and who set it and when (set_by_self: you). Change one with set-platform-setting. Takes no parameters.",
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
                          "required": ["name", "category", "label", "description", "type", "unit", "value", "default", "minimum", "maximum", "is_default", "set_by", "set_by_self", "set_at"],
                          "properties": {
                            "name": { "type": "string", "description": "The setting, as set-platform-setting's Name takes it" },
                            "category": { "type": "string", "enum": ["Storage", "Funding", "Prices", "Console", "Jobs", "Market", "Sizes", "General"], "description": "The group the setting is read in, in the catalogue's order: the admin page shows one tab for each" },
                            "label": { "type": "string", "description": "The setting in a few words, for a person" },
                            "description": { "type": "string", "description": "What the setting governs and where an account meets it" },
                            "type": { "type": "string", "enum": ["integer", "sites", "text"] },
                            "unit": { "type": "string", "description": "The unit of value, default, minimum and maximum (bytes for the registry quota)" },
                            "value": { "type": ["integer", "string"], "description": "The value it holds now: a whole number, for jobs.allowed_sites (type sites) the hosts separated by commas, or for console.model (type text) the model's name" },
                            "default": { "type": ["integer", "string"], "description": "The value it holds while no administrator has set one" },
                            "minimum": { "type": ["integer", "null"], "description": "Null for a setting that holds no number" },
                            "maximum": { "type": ["integer", "null"], "description": "Null for a setting that holds no number" },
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
                        object value = d.IsSites ? string.Join(',', PlatformSettings.Sites(set)) : d.IsText ? d.TextOf(held) : d.ValueOf(held);
                        var isDefault = held is null || (d.IsSites ? held.Value == d.DefaultSites : d.IsText ? d.TextOf(held) != held.Value : d.ValueOf(held).ToString(System.Globalization.CultureInfo.InvariantCulture) != held.Value);
                        return new
                        {
                            name = d.Name,
                            category = d.Category,
                            label = d.Label,
                            description = PlatformSettings.FindAccountOwn(d.Name) is null ? d.Description : $"{d.Description} {PlatformSettings.OwnValueHeld}",
                            type = d.IsSites ? "sites" : d.IsText ? "text" : "integer",
                            unit = d.Unit,
                            value,
                            @default = d.IsSites ? d.DefaultSites : d.IsText ? d.DefaultText : (object)d.Default,
                            minimum = d.IsSites || d.IsText ? null : (long?)d.Minimum,
                            maximum = d.IsSites || d.IsText ? null : (long?)d.Maximum,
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
            Schema: "get-account-prices",
            Version: "1.0",
            Description: "One account's prices (spec#201): each amount set-account-price can override for it, with the global value get-platform-settings holds, the account's override when an administrator set one, the value that holds for it, and who set it and when. Amounts are in millionths of the menu's currency per hour, a return multiplier in hundredths. Parameter: account= the account's id, as get-fleet shows it.",
            ParametersSchema: """
                {
                  "description": "One account's prices.",
                  "parameters": {
                    "type": "object",
                    "required": ["account"],
                    "properties": { "account": { "type": "string", "description": "The account's id, as get-fleet shows it" } },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["account", "amounts"],
                    "properties": {
                      "account": { "type": "string" },
                      "amounts": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["name", "label", "description", "unit", "global", "override", "value", "minimum", "maximum", "set_by", "set_by_self", "set_at"],
                          "properties": {
                            "name": { "type": "string", "description": "The amount, as set-account-price's Name takes it" },
                            "label": { "type": "string", "description": "The amount in a few words, for a person" },
                            "description": { "type": "string", "description": "What it governs, and whether it applies yet" },
                            "unit": { "type": "string" },
                            "global": { "type": "integer", "description": "What every account holds with no override" },
                            "override": { "type": ["integer", "null"], "description": "This account's own value; null while it holds the global one" },
                            "value": { "type": "integer", "description": "What holds for this account" },
                            "minimum": { "type": "integer" },
                            "maximum": { "type": "integer" },
                            "set_by": { "type": ["string", "null"], "description": "The administrator who set the override; null with none" },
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
                var account = QueryParameters.Get(p, "account");
                if (account is null) return QueryResult.Error("INVALID_PARAMETER", "account is required: the account's id, as get-fleet shows it.");
                if (string.Equals(account.Trim(), settings.FleetTenantId.Trim(), StringComparison.OrdinalIgnoreCase))
                    return QueryResult.Error("INVALID_PARAMETER", "account: the fleet's amounts are the platform's own: read them with get-platform-settings.");
                var caller = QueryParameters.Get(p, QueryEndpoint.AdminParameter);
                var (exists, holder) = await reader.TryGetAccountAsync(account);
                var (globalRead, global) = exists ? await reader.TryGetPlatformSettingsAsync() : (false, []);
                var (accountRead, own) = globalRead ? await reader.TryGetTenantSettingsAsync(account) : (false, []);
                if (!accountRead) return QueryResult.Unavailable("UNAVAILABLE", "The account's prices could not be read; try again in a moment.");
                if (holder is null || holder.ClosedAt is not null) return QueryResult.Error("INVALID_PARAMETER", "account: no open account has this id; get-fleet lists the accounts that host a node.");
                return QueryResult.Ok(new
                {
                    account,
                    amounts = PlatformSettings.AccountPrices.Select(d =>
                    {
                        var held = own.FirstOrDefault(s => s.Name == d.Name);
                        long? overridden = held is not null && long.TryParse(held.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) && v >= d.Minimum && v <= d.Maximum ? v : null;
                        var isGlobal = PlatformSettings.Find(d.Name) is not null;
                        var general = isGlobal ? PlatformSettings.Value(global, d.Name) : d.Default;
                        return new
                        {
                            name = d.Name,
                            label = d.Label,
                            description = isGlobal ? $"{d.Description} {PlatformSettings.OverrideHeld}" : d.Description,
                            unit = d.Unit,
                            global = general,
                            @override = overridden,
                            value = overridden ?? general,
                            minimum = d.Minimum,
                            maximum = d.Maximum,
                            set_by = overridden is null ? null : held!.SenderId,
                            set_by_self = overridden is not null && caller is not null && held!.SenderKind == CommandSender.Admin && string.Equals(held.SenderId, caller, StringComparison.Ordinal),
                            set_at = overridden is null ? null : held!.SetAt
                        };
                    }).ToArray()
                });
            },
            Scope: QueryLanes.Admin));

        endpoint.Register(new QueryRegistration(
            Schema: "get-account-settings",
            Version: "1.0",
            Description: "One account's own values of the platform's settings (spec#148): each setting set-account-setting can give it its own value of, the registry quota first, with the platform's value get-platform-settings holds, the account's own when an administrator gave it one, the value that holds for it, its unit and bounds, and who set it and when. The account reads what holds for it where the setting applies (get-registry's quota_bytes). Parameter: account= the account's id, as the admin feed's facts and get-fleet name it.",
            ParametersSchema: """
                {
                  "description": "One account's own values of the platform's settings.",
                  "parameters": {
                    "type": "object",
                    "required": ["account"],
                    "properties": { "account": { "type": "string", "description": "The account's id, as the admin feed's facts and get-fleet name it" } },
                    "additionalProperties": false
                  },
                  "response": {
                    "type": "object",
                    "required": ["account", "settings"],
                    "properties": {
                      "account": { "type": "string" },
                      "settings": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["name", "label", "description", "unit", "global", "override", "value", "minimum", "maximum", "set_by", "set_by_self", "set_at"],
                          "properties": {
                            "name": { "type": "string", "description": "The setting, as set-account-setting's Name takes it" },
                            "label": { "type": "string", "description": "The setting in a few words, for a person" },
                            "description": { "type": "string", "description": "What it governs" },
                            "unit": { "type": "string" },
                            "global": { "type": "integer", "description": "What every account holds with no value of its own: the platform's" },
                            "override": { "type": ["integer", "null"], "description": "This account's own value; null while it holds the platform's" },
                            "value": { "type": "integer", "description": "What holds for this account" },
                            "minimum": { "type": "integer" },
                            "maximum": { "type": "integer" },
                            "set_by": { "type": ["string", "null"], "description": "The administrator who gave it its own value; null with none" },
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
                var account = QueryParameters.Get(p, "account");
                if (account is null) return QueryResult.Error("INVALID_PARAMETER", "account is required: the account's id, as the admin feed's facts and get-fleet name it.");
                if (string.Equals(account.Trim(), settings.FleetTenantId.Trim(), StringComparison.OrdinalIgnoreCase))
                    return QueryResult.Error("INVALID_PARAMETER", "account: the fleet's account rents nothing and holds the platform's values: read them with get-platform-settings.");
                var caller = QueryParameters.Get(p, QueryEndpoint.AdminParameter);
                var (exists, holder) = await reader.TryGetAccountAsync(account);
                var (globalRead, global) = exists ? await reader.TryGetPlatformSettingsAsync() : (false, []);
                var (accountRead, own) = globalRead ? await reader.TryGetTenantSettingsAsync(account) : (false, []);
                if (!accountRead) return QueryResult.Unavailable("UNAVAILABLE", "The account's settings could not be read; try again in a moment.");
                if (holder is null || holder.ClosedAt is not null) return QueryResult.Error("INVALID_PARAMETER", "account: no open account has this id; the admin feed's facts and get-fleet name accounts.");
                return QueryResult.Ok(new
                {
                    account,
                    settings = PlatformSettings.AccountOwn.Select(d =>
                    {
                        var held = own.FirstOrDefault(s => s.Name == d.Name);
                        var overridden = PlatformSettings.OwnValue(d, own);
                        var general = d.ValueOf(global.FirstOrDefault(s => s.Name == d.Name));
                        return new
                        {
                            name = d.Name,
                            label = d.Label,
                            description = d.Description,
                            unit = d.Unit,
                            global = general,
                            @override = overridden,
                            value = overridden ?? general,
                            minimum = d.Minimum,
                            maximum = d.Maximum,
                            set_by = overridden is null ? null : held!.SenderId,
                            set_by_self = overridden is not null && caller is not null && held!.SenderKind == CommandSender.Admin && string.Equals(held.SenderId, caller, StringComparison.Ordinal),
                            set_at = overridden is null ? null : held!.SetAt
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

        endpoint.Register(new QueryRegistration(
            Schema: "get-model-keys",
            Version: "1.0",
            Description: "Whether the account holds its own key for a model provider, which the Console then runs on in place of the platform's. Never the key: only its last four characters and when it was set, which set-model-provider-key and clear-model-provider-key change.",
            ParametersSchema: """
                {
                  "description": "The account's own keys for model providers. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["keys"],
                    "properties": {
                      "keys": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["provider", "configured", "key_hint", "set_at"],
                          "properties": {
                            "provider": { "type": "string", "description": "The model provider, as set-model-provider-key's Provider takes it" },
                            "configured": { "type": "boolean", "description": "Whether the account holds a key for it" },
                            "key_hint": { "type": ["string", "null"], "description": "The key's last four characters; null while it holds none" },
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
                var (ok, keys) = await reader.TryGetModelProviderKeysAsync(tenant);
                if (!ok) return QueryResult.Unavailable("UNAVAILABLE", "The account's model keys could not be read; try again in a moment.");
                return QueryResult.Ok(new
                {
                    keys = ConsoleModels.Providers.Select(provider =>
                    {
                        var held = keys.FirstOrDefault(k => k.Provider == provider);
                        return new { provider, configured = held is not null, key_hint = held?.Hint, set_at = held?.SetAt };
                    }).ToArray()
                });
            }));
    }
}
