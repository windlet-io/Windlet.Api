using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Queries;

/// <summary>
/// What the signed-in person is about to approve: the registration a code names, read on their own account before
/// approve-registration. A code names someone's pending registration, so a wrong one is counted against the caller as a
/// wrong decision is (<see cref="WrongCodes"/>): five in fifteen minutes refuse the lookups until the window moves on.
/// </summary>
public static class RegistrationQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, InMemoryPlatform platform, WrongCodes wrongCodes, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-registration",
            Version: "1.0",
            Description: "What the person is about to approve: the pending registration the code names, the label the agent gave itself, when it expires, and the registration id approve-registration and deny-registration take. Read by the activation page with the person's session; a code that names no live pending registration is not found, and five wrong codes in fifteen minutes refuse the caller until the window moves on. Parameter: userCode, the eight symbols the agent showed the person.",
            ParametersSchema: """
                {
                  "description": "One pending registration by the code the agent showed.",
                  "parameters": { "type": "object", "required": ["userCode"], "properties": { "userCode": { "type": "string", "maxLength": 16 } }, "additionalProperties": false },
                  "response": {
                    "type": "object",
                    "required": ["registrationId", "agentLabel", "userCode", "expiresAt", "keyModel"],
                    "properties": {
                      "registrationId": { "type": "string" },
                      "agentLabel": { "type": "string" },
                      "connection": { "type": ["string", "null"] },
                      "userCode": { "type": "string" },
                      "expiresAt": { "type": "string", "format": "date-time" },
                      "credentialLifetime": { "type": "string" },
                      "keyModel": { "type": "string" }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var caller = QueryParameters.Get(p, QueryEndpoint.CallerParameter) ?? tenant;
                if (wrongCodes.Wait(caller) is { } wait)
                    return QueryResult.TooMany("RATE_LIMITED", $"Too many wrong codes: {WrongCodes.Limit} in {wrongCodes.Window.TotalMinutes:0} minutes. Wait up to {wrongCodes.Window.TotalMinutes:0} minutes, then try again.", (int)Math.Ceiling(wait.TotalSeconds));
                var code = QueryParameters.Get(p, "userCode");
                if (!UserCode.IsValid(code)) return Wrong(wrongCodes, caller);
                var (ok, r) = await platform.TryGetPendingRegistrationByUserCodeAsync(UserCode.Normalize(code));
                if (!ok) return QueryResult.Error("DATA_ERROR", "The registrations could not be read; try again.");
                if (r is null || r.EffectiveStatus(DateTime.UtcNow) != RegistrationStatus.Pending) return Wrong(wrongCodes, caller);
                return QueryResult.Ok(new
                {
                    registrationId = r.Id,
                    agentLabel = r.AgentLabel,
                    connection = r.Connection,
                    userCode = UserCode.Format(UserCode.Normalize(r.UserCode)),
                    expiresAt = r.ExpiresAt,
                    credentialLifetime = r.CredentialLifetime,
                    keyModel = "single-key: approving replaces the account's existing agent key."
                });
            }));
    }

    /// <summary>A wrong code: counted against the caller, never kept or logged.</summary>
    private static QueryResult Wrong(WrongCodes wrongCodes, string caller)
    {
        wrongCodes.Miss(caller);
        return QueryResult.Missing("REGISTRATION_NOT_FOUND", "No pending registration for that code. It may have expired - ask the agent to start again - or the code is not the one it showed you.");
    }
}
