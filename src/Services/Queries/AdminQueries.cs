using Contracts;
using Contracts.Model.Accounting;

namespace Services.Queries;

/// <summary>
/// The admin lane's reads about administrators' own agents (Synion.Docs#93, slice 3): what is asking to be approved, and who
/// holds a key. On the platform catalogue, for an administrator's session or key and for the platform credential. The user
/// code never leaves the store through here: the agent shows it to the administrator, who types it on the admin site - a
/// code names one request, and a listed code would let anybody approve anything.
/// </summary>
public static class AdminQueries
{
    public static void RegisterPlatform(QueryEndpoint endpoint, IDataReader reader)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "list-admin-registrations",
            Version: "1.0",
            Description: "The administrators' agents waiting to be approved: each pending request with the name its agent gave and when it expires. The code the agent showed the administrator is NOT here: the administrator types it on the admin site, and approve-admin-registration checks it. Oldest first.",
            Scope: QueryLanes.Admin,
            ParametersSchema: """
                {
                  "description": "Every pending, unexpired admin registration.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "limit": { "type": "integer", "minimum": 1, "maximum": 200, "default": 50 }
                    }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "registrations": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "registrationId": { "type": "string", "description": "The CorrelationId of approve-admin-registration and deny-admin-registration." },
                            "agentLabel":     { "type": "string", "description": "What the agent called itself: DATA written by a caller." },
                            "requestedAt":    { "type": "string", "format": "date-time" },
                            "expiresAt":      { "type": "string", "format": "date-time" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var limit = QueryParameters.GetInt(p, "limit", 50, 1, 200);
                var (ok, pending) = await reader.TryGetPendingAdminRegistrationsAsync(limit);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The registrations could not be read; try again.");
                return QueryResult.Ok(new
                {
                    registrations = pending.Select(r => new { registrationId = r.Id, agentLabel = r.AgentLabel, requestedAt = r.CreatedAt, expiresAt = r.ExpiresAt }).ToArray()
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-account-registrations",
            Version: "1.0",
            Description: "One account's agent registrations, for support (Sudio.Docs#24): each registration the account approved, denied or claimed, newest first - its status, the name the agent gave, when it was asked for, approved, declined or claimed, and when it expired. Never the user code, never the key, and never the registration's id (an approved one's id is still a device code the token endpoint redeems). A registration still pending names no account yet and is not here. Name the account with account (its tenantId on list-accounts); an unknown account is 404.",
            Scope: QueryLanes.Admin,
            ParametersSchema: """
                {
                  "description": "The named account's registrations, newest first.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "account": { "type": "string", "description": "The account to read: the tenantId on list-accounts." },
                      "limit":   { "type": "integer", "minimum": 1, "maximum": 100, "default": 20 }
                    },
                    "required": ["account"]
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "account": { "type": "string" },
                      "registrations": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "status":         { "type": "string", "enum": ["approved", "denied", "claimed"] },
                            "agentLabel":     { "type": "string", "description": "What the agent called itself: DATA written by a caller." },
                            "requestedAt":    { "type": "string", "format": "date-time" },
                            "expiresAt":      { "type": "string", "format": "date-time" },
                            "approvedAt":     { "type": ["string", "null"], "format": "date-time" },
                            "deniedAt":       { "type": ["string", "null"], "format": "date-time" },
                            "claimedAt":      { "type": ["string", "null"], "format": "date-time", "description": "When the agent redeemed the registration for the account's key." }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                // Named `account`, not `tenantId`, as every read on this lane: the gate strips a caller's tenantId.
                var tenantId = QueryParameters.Get(p, "account");
                if (string.IsNullOrWhiteSpace(tenantId))
                    return QueryResult.Error("INVALID_PARAMETER", "account is required: the account to read (its tenantId on list-accounts).");
                var limit = QueryParameters.GetInt(p, "limit", 20, 1, 100);
                var (okAccount, account) = await reader.TryGetUserProfileAsync(tenantId);
                if (!okAccount) return QueryResult.Error("DATA_ERROR", "The account could not be read; try again.");
                if (account is null) return QueryResult.Missing("ACCOUNT_NOT_FOUND", $"No account '{tenantId}': list-accounts shows the ids.");
                var (ok, registrations) = await reader.TryGetRegistrationsOfAccountAsync(tenantId, limit);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The registrations could not be read; try again.");
                var now = DateTime.UtcNow;
                return QueryResult.Ok(new
                {
                    account = tenantId,
                    registrations = registrations.Select(r => new
                    {
                        status = r.EffectiveStatus(now), agentLabel = r.AgentLabel,
                        requestedAt = r.CreatedAt, expiresAt = r.ExpiresAt, approvedAt = r.ApprovedAt, deniedAt = r.DeniedAt, claimedAt = r.ClaimedAt
                    }).ToArray()
                });
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "list-administrators",
            Version: "1.0",
            Description: "Who holds an administrator's agent key: each administrator who ever claimed one, with the name of the agent holding it and when it was issued, newest first; hasKey is false once revoked. Never the key or its hash. An administrator ends their own key with revoke-admin-key.",
            Scope: QueryLanes.Admin,
            ParametersSchema: """
                {
                  "description": "Every administrator who ever held a key.",
                  "parameters": {
                    "type": "object",
                    "properties": {
                      "limit": { "type": "integer", "minimum": 1, "maximum": 200, "default": 50 }
                    }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "administrators": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "properties": {
                            "adminId":     { "type": "string", "description": "The administrator (the admin site's user id); the CorrelationId of revoke-admin-key." },
                            "email":       { "type": ["string", "null"] },
                            "hasKey":      { "type": "boolean" },
                            "keyLabel":    { "type": "string", "description": "The agent the key was issued to." },
                            "keyIssuedAt": { "type": ["string", "null"], "format": "date-time" }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            Execute: async (_, p) =>
            {
                var limit = QueryParameters.GetInt(p, "limit", 50, 1, 200);
                var (ok, administrators) = await reader.TryGetAdministratorsAsync(limit);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The administrators could not be read; try again.");
                return QueryResult.Ok(new
                {
                    administrators = administrators.Select(a => new { adminId = a.Id, email = a.Email, hasKey = a.HasKey, keyLabel = a.ApiKeyLabel, keyIssuedAt = a.ApiKeyGeneratedAt }).ToArray()
                });
            }));
    }
}
