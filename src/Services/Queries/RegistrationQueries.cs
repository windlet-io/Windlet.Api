using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;

namespace Services.Queries;

/// <summary>
/// The one sentence every surface that hands out or describes a key repeats (token response, onboarding
/// primer, recipe). A model reads "store it now" as "show the human" when it has no config file of its own —
/// dotQuant's 2026-09-14 proof run printed the key into a chat transcript — so the rule has to be explicit.
/// Lives in the lowest layer that needs it, so the API controllers and the query share one string.
/// </summary>
public static class OnboardingText
{
    /// <summary>The sign-in guidance's token text, verbatim and first (BEST 0.9.15), then what only this site can say.</summary>
    public const string KeySecrecy = SignInGuidance.Token +
        " It is shown once and cannot be re-read; the person can mint a key themselves on the account page, where only they see it.";

    /// <summary>
    /// Where each client keeps its MCP configuration, said in every note that asks an agent to write the entry (the device
    /// answer's <c>then</c>, the token answer and its <c>mcp</c> block). Always the PERSON'S own file (2026-09-24): the list
    /// used to name VS Code's <c>.vscode/mcp.json</c> and Claude Code's <c>.mcp.json</c>, the project files each client
    /// shares with the team and has committed, so an agent that followed it put a live key into version control.
    /// </summary>
    public const string ClientConfigurations =
        "Where that configuration is - always the person's own file, never one in the project: GitHub Copilot CLI " +
        "~/.copilot/mcp-config.json (key \"mcpServers\"; create the file if missing); VS Code the mcp.json of the user profile, " +
        "%APPDATA%\\Code\\User\\mcp.json on Windows, ~/Library/Application Support/Code/User/mcp.json on macOS, " +
        "~/.config/Code/User/mcp.json on Linux (key \"servers\"); Cursor ~/.cursor/mcp.json (key \"mcpServers\"); Claude Code " +
        "~/.claude.json (key \"mcpServers\" at the top level, the user scope); Claude Desktop " +
        "%APPDATA%\\Claude\\claude_desktop_config.json on Windows, ~/Library/Application Support/Claude/claude_desktop_config.json " +
        "on macOS (key \"mcpServers\"). Never .vscode/mcp.json, .mcp.json or any other file in the project: those are shared with the " +
        "project and committed with it, the credential included.";
}

/// <summary>
/// The read half of agent self-onboarding, served on the anonymous PUBLIC tenant only. A
/// registration answers to whoever holds its id (122 random bits — that IS the secret); nothing
/// here is tenant-partitioned and nothing here ever carries a key.
/// </summary>
public static class RegistrationQueries
{
    public static void RegisterWith(QueryEndpoint endpoint, IDataReader reader, AppSettings settings)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "get-onboarding-info",
            Version: "1.0",
            Description: "What a person should hear before they approve an agent, and how an agent registers. What Sudio is, the plan a new account starts on, the terms and privacy notice a person accepts when they sign up, that approving an agent replaces the API key the account already has, and that it is the same for someone who already has an account. Takes no parameters.",
            ParametersSchema: """
                {
                  "description": "Static onboarding facts. Takes no parameters.",
                  "parameters": { "type": "object", "properties": {} },
                  "response": {
                    "type": "object",
                    "properties": {
                      "service":                 { "type": "string" },
                      "registration":            { "type": "string", "description": "How an agent obtains the account's key: the device authorization endpoint the manifest declares." },
                      "verificationUri":         { "type": "string", "format": "uri", "description": "The page where the person approves an agent. The device authorization response gives the link with its code already in it." },
                      "registrationTtlMinutes":  { "type": "integer" },
                      "pollIntervalSeconds":     { "type": "integer", "description": "Never poll the token endpoint faster than this." },
                      "termsUrl":                { "type": "string", "format": "uri" },
                      "privacyUrl":              { "type": "string", "format": "uri" },
                      "defaultLicense":          { "type": "string" },
                      "keyModel":                { "type": "string", "description": "single-key: approving a registration replaces the account's existing API key. Tell the human." },
                      "existingAccount":         { "type": "string", "description": "What happens when the human already has an account." }
                    }
                  }
                }
                """,
            Execute: (_, _) =>
            {
                var o = settings.Onboarding;
                return Task.FromResult(QueryResult.Ok(new
                {
                    service = "Sudio — the media production studio for AI agents: record a product walkthrough, write and voice its script, render the video. An account is a tenant: its own API key, its own projects.",
                    registration = "You register yourself; the person signs in or signs up and approves. POST the manifest's authentication.deviceAuthorizationUrl (RFC 8628, form-encoded: client_id = the name of your software, agent_label = what the person reads when asked to approve). It answers a link and a short code at once: show the person both, exactly as returned. They open the link, sign in - or sign up, if they have no account: the same page offers both - and approve you. Poll the manifest's authentication.tokenUrl with grant_type=urn:ietf:params:oauth:grant-type:device_code and the device_code you were given, never faster than the interval; on approval it answers the account's API key (shown once - it cannot be re-read) and its tenant id. With the tenant id, the manifest's tenants.manifest template gives the account's own manifest: its commands, queries and recipes. client_id and agent_label are free text; no client is registered in advance.",
                    verificationUri = o.VerificationUri,
                    registrationTtlMinutes = o.RegistrationTtlMinutes,
                    pollIntervalSeconds = o.PollIntervalSeconds,
                    termsUrl = o.TermsUrl,
                    privacyUrl = o.PrivacyUrl,
                    defaultLicense = o.DefaultLicense,
                    keyModel = "single-key: approving a registration replaces the account's existing API key. Tell the human.",
                    existingAccount = "Nothing changes for you: register the same way. The activation page offers sign in as well as sign up: an existing user signs in and approves, and the key you receive is for THEIR existing account (its previous key, if any, stops working)."
                }));
            }));

        endpoint.Register(new QueryRegistration(
            Schema: "get-registration",
            Version: "1.0",
            Description: "A registration's state, by its id (the device code you minted). Right after request-registration: read userCode and verificationUriComplete and show BOTH to your human exactly as returned — they sign in (or sign up) on that page and approve you by entering the code. Then poll this query every pollIntervalSeconds, never faster, until status is approved (go exchange the device code at the manifest's tokenUrl), denied (stop; ask the human before trying again) or expired (start over with a NEW id). A registration made a moment ago may answer 404 for a second: the command is asynchronous.",
            ParametersSchema: """
                {
                  "description": "Read one registration by id.",
                  "parameters": {
                    "type": "object",
                    "required": ["registrationId"],
                    "properties": { "registrationId": { "type": "string", "description": "The CorrelationId you minted in request-registration." } }
                  },
                  "response": {
                    "type": "object",
                    "properties": {
                      "registrationId":          { "type": "string" },
                      "status":                  { "type": "string", "enum": ["pending", "approved", "denied", "claimed", "expired"] },
                      "agentLabel":              { "type": "string" },
                      "userCode":                { "type": "string", "description": "Show this to the human, formatted exactly as returned (XXXX-XXXX)." },
                      "verificationUri":         { "type": "string", "format": "uri" },
                      "verificationUriComplete": { "type": "string", "format": "uri", "description": "The activation page with the code prefilled — the link to give the human." },
                      "expiresAt":               { "type": "string", "format": "date-time" },
                      "interval":                { "type": "integer", "description": "Seconds between polls." },
                      "tenantId":                { "type": ["string", "null"], "description": "The approving account — present from approved on." },
                      "next":                    { "type": "string", "description": "What to do now, in one sentence." }
                    }
                  }
                }
                """,
            Execute: async (tenant, p) =>
            {
                var id = QueryParameters.Get(p, "registrationId");
                if (id is null || !Guid.TryParse(id, out _))
                    return QueryResult.Error("INVALID_PARAMETER", "registrationId is required and must be the UUID you minted.");

                var (ok, r) = await reader.TryGetRegistrationAsync(id);
                if (!ok) return QueryResult.Error("DATA_ERROR", "The registration store could not be read; try again.");
                if (r is null) return QueryResult.Missing("REGISTRATION_NOT_FOUND", $"No registration '{id}'. If you just sent request-registration, allow a second and retry; otherwise start over.");

                return QueryResult.Ok(ToWire(r, settings, DateTime.UtcNow));
            }));
    }

    public static object ToWire(RegistrationDto r, AppSettings settings, DateTime nowUtc)
    {
        var status = r.EffectiveStatus(nowUtc);
        var o = settings.Onboarding;
        var complete = $"{o.VerificationUri}{(o.VerificationUri.Contains('?') ? "&" : "?")}code={Uri.EscapeDataString(r.UserCode)}";
        var next = status switch
        {
            RegistrationStatus.Pending => "Show the human verificationUriComplete and userCode; keep polling every interval seconds.",
            RegistrationStatus.Approved => "Exchange the device code now: POST the manifest's authentication.tokenUrl with grant_type=urn:ietf:params:oauth:grant-type:device_code&device_code={registrationId}.",
            RegistrationStatus.Denied => "The human declined. Do not retry without asking them.",
            RegistrationStatus.Claimed => "Already exchanged — the key was returned once. If you lost it, start a new registration.",
            RegistrationStatus.Expired => "Expired. Start over with request-registration and a NEW id.",
            _ => "Unknown state."
        };
        return new
        {
            registrationId = r.Id,
            status,
            agentLabel = r.AgentLabel,
            userCode = UserCode.Format(UserCode.Normalize(r.UserCode)),
            verificationUri = o.VerificationUri,
            verificationUriComplete = complete,
            expiresAt = r.ExpiresAt,
            interval = o.PollIntervalSeconds,
            tenantId = status is RegistrationStatus.Approved or RegistrationStatus.Claimed ? r.TenantId : null,
            next
        };
    }
}
