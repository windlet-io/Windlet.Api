using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// The admin lane's reads (Windlet.Ui#29): what an administrator is about to approve, and who holds an admin key. Read on the
/// platform tenant's route with an administrator's session or admin key (the platform's own key reads them too); an
/// account's credential never sees them. A code names someone's pending request, so a wrong one counts against the
/// administrator as a wrong decision does (<see cref="WrongCodes"/>).
/// </summary>
public static class AdminQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader, WrongCodes wrongCodes)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-admin-registration",
            Version: "1.0",
            Description: "What the administrator is about to approve: the pending admin registration the code names, the label the agent gave itself, when it expires, and the registration id approve-admin-registration and deny-admin-registration take. Read by the admin site's activation page; a code that names no live pending request is not found, and five wrong codes in fifteen minutes refuse the administrator until the window moves on. Parameter: userCode, the eight symbols the agent showed the administrator.",
            ParametersSchema: """
                {
                  "description": "One pending admin registration by the code the agent showed.",
                  "parameters": { "type": "object", "required": ["userCode"], "properties": { "userCode": { "type": "string", "maxLength": 16 } }, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["registrationId", "agentLabel", "userCode", "expiresAt", "keyModel"],
                    "properties": {
                      "registrationId": { "type": "string" },
                      "agentLabel": { "type": "string" },
                      "userCode": { "type": "string" },
                      "expiresAt": { "type": "string", "format": "date-time" },
                      "keyModel": { "type": "string" }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var caller = $"admin:{QueryParameters.Get(p, QueryEndpoint.AdminParameter) ?? tenant}";
                if (wrongCodes.Wait(caller) is { } wait)
                    return QueryResult.TooMany("RATE_LIMITED", $"Too many wrong codes: {WrongCodes.Limit} in {wrongCodes.Window.TotalMinutes:0} minutes. Wait up to {wrongCodes.Window.TotalMinutes:0} minutes, then try again.", (int)Math.Ceiling(wait.TotalSeconds));
                var code = QueryParameters.Get(p, "userCode");
                if (!UserCode.IsValid(code)) return Wrong(wrongCodes, caller);
                var (ok, r) = await reader.TryGetPendingAdminRegistrationByUserCodeAsync(UserCode.Normalize(code));
                if (!ok) return QueryResult.Unavailable("UNAVAILABLE", "The admin registrations could not be read; try again in a moment.");
                if (r is null || r.EffectiveStatus(DateTime.UtcNow) != RegistrationStatus.Pending) return Wrong(wrongCodes, caller);
                return QueryResult.Ok(new
                {
                    registrationId = r.Id,
                    agentLabel = r.AgentLabel,
                    userCode = UserCode.Format(UserCode.Normalize(r.UserCode)),
                    expiresAt = r.ExpiresAt,
                    keyModel = "single-key: approving replaces the admin key your last agent held."
                });
            },
            Scope: QueryLanes.Admin));

        endpoint.Register(new QueryRegistration(
            Schema: "get-administrators",
            Version: "1.0",
            Description: "Who holds an admin key: each administrator on the platform's list with an agent key, the key's label and when it was issued, and which of them is you (self). Never the key nor its hash. An administrator ends their own key with revoke-admin-key, and anyone's with forget-apikey; one who has no key here has never approved an agent, or revoked theirs.",
            ParametersSchema: """
                {
                  "description": "The administrators holding an admin key.",
                  "parameters": { "type": "object", "properties": {}, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["administrators"],
                    "properties": {
                      "administrators": {
                        "type": "array",
                        "items": {
                          "type": "object",
                          "required": ["adminId", "keyLabel", "self"],
                          "properties": {
                            "adminId": { "type": "string" },
                            "email": { "type": ["string", "null"] },
                            "keyLabel": { "type": "string" },
                            "keyCreatedAt": { "type": ["string", "null"], "format": "date-time" },
                            "self": { "type": "boolean" }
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
                var (ok, administrators) = await reader.TryGetAdministratorsAsync();
                if (!ok) return QueryResult.Unavailable("UNAVAILABLE", "The administrators could not be read; try again in a moment.");
                return QueryResult.Ok(new
                {
                    administrators = administrators.OrderBy(a => a.KeyCreatedAt).Select(a => new
                    {
                        adminId = a.Id,
                        email = a.Email,
                        keyLabel = a.KeyLabel,
                        keyCreatedAt = a.KeyCreatedAt,
                        self = caller is not null && string.Equals(a.Id, caller, StringComparison.Ordinal)
                    }).ToArray()
                });
            },
            Scope: QueryLanes.Admin));
    }

    /// <summary>A wrong code: counted against the administrator, never kept or logged.</summary>
    private static QueryResult Wrong(WrongCodes wrongCodes, string caller)
    {
        wrongCodes.Miss(caller);
        return QueryResult.Missing("REGISTRATION_NOT_FOUND", "No pending admin registration for that code. It may have expired - ask the agent to start again - or the code is not the one it showed you.");
    }
}
