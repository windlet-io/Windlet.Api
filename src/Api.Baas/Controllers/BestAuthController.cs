using Api.Baas.Auth;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Api.Baas.Controllers;

/// <summary>
/// The BEST token endpoint (advertised as <c>authentication.tokenUrl</c>) — an RFC 6749 token
/// endpoint with two grants:
///
/// <b>client_credentials</b> (BEST 0.9.8): exchanges the long-lived tenant API key for a short-lived
/// READ-ONLY token a header-constrained client may carry as <c>?access_token=</c>.
///
/// <b>urn:ietf:params:oauth:grant-type:device_code</b> (RFC 8628 §3.4): the last step of agent
/// registration. The device code is the secret the device authorization endpoint generated
/// (<see cref="DeviceAuthorizationController"/>, BEST 0.9.11); once the human has approved the registration on
/// the activation page, this mints the tenant's API key, records only its hash (ClaimRegistration → the
/// Accounting component) and returns the plaintext ONCE with the tenant id. Pending / expired / denied /
/// already-claimed answer the RFC 8628 §3.5 error codes.
/// The OLDER form of the same grant is still served beside it: a registration the agent opened itself with
/// request-registration, redeemed with the id it minted. It goes when its callers have moved.
///
/// <b>authorization_code</b> (2026-09-20, the hosted MCP endpoint): the same registration, approved on the same page,
/// redeemed by a connector that was sent through the browser instead of polling (<see cref="ConnectorAuthController"/>).
/// It ends in the same ONE key per account, handed over as a Bearer that names the account too.
///
/// Wire shape is RFC 6749/8628, not the BEST error envelope. Every response is no-store; the
/// request body (which carries the long-lived secret in either grant) is never logged.
/// </summary>
[AllowAnonymous]
[ApiController]
public class BestAuthController(
    IDataReader dataReader,
    ICloudEventsHandler cloudEventsHandler,
    DeviceCodeTracker tracker,
    DeviceAuthorizations deviceAuthorizations,
    AdminDeviceAuthorizations adminDeviceAuthorizations,
    ConnectorAuthorizations connectorAuthorizations,
    AppSettings settings,
    ILogger<BestAuthController> logger) : ControllerBase
{
    public const string TokenPath = "/api/best/auth/token";
    public const string DeviceCodeGrant = "urn:ietf:params:oauth:grant-type:device_code";

    [HttpPost("~" + TokenPath)]
    [Consumes("application/x-www-form-urlencoded")]
    public async Task<IActionResult> Exchange(
        [FromForm(Name = "grant_type")] string? grantType,
        [FromForm(Name = "client_id")] string? clientId,
        [FromForm(Name = "client_secret")] string? clientSecret,
        [FromForm(Name = "device_code")] string? deviceCode,
        [FromForm(Name = "code")] string? code = null,
        [FromForm(Name = "code_verifier")] string? codeVerifier = null,
        [FromForm(Name = "redirect_uri")] string? redirectUri = null)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        return grantType switch
        {
            "client_credentials" => await ClientCredentialsAsync(clientId, clientSecret),
            DeviceCodeGrant => await DeviceCodeAsync(deviceCode),
            "authorization_code" when settings.Connector.Enabled => await AuthorizationCodeAsync(code, codeVerifier, clientId, redirectUri),
            _ => BadRequest(new { error = "unsupported_grant_type", error_description = $"grant_type must be {DeviceCodeGrant} (with device_code and client_id){(settings.Connector.Enabled ? ", or authorization_code for a connector" : "")}." })
        };
    }

    // ── client_credentials (0.9.8 read-only exchange) ─────────────────────────

    private async Task<IActionResult> ClientCredentialsAsync(string? clientId, string? clientSecret)
    {
        if (string.IsNullOrWhiteSpace(settings.BestAuth.TokenSigningSecret))
            return NotFound(); // lane not enabled on this host — and not advertised either
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            return BadRequest(new { error = "invalid_request" });

        if (!await dataReader.TryValidateApiKeyAsync(clientId, AuthConstants.Sha256Hex(clientSecret)))
            return Unauthorized(new { error = "invalid_client" });

        var ttl = TimeSpan.FromSeconds(Math.Max(60, settings.BestAuth.TokenTtlSeconds));
        var token = BestAccessToken.Issue(clientId, ttl, settings.BestAuth.TokenSigningSecret, DateTimeOffset.UtcNow);
        logger.LogInformation("BEST token exchange: issued a {TtlSeconds}s read-only token for tenant '{TenantId}'", (int)ttl.TotalSeconds, clientId);

        return Ok(new { access_token = token, token_type = "Bearer", expires_in = (int)ttl.TotalSeconds, scope = "read" });
    }

    // ── device_code (RFC 8628 — agent self-onboarding) ────────────────────────

    private async Task<IActionResult> DeviceCodeAsync(string? deviceCode)
    {
        if (string.IsNullOrWhiteSpace(deviceCode))
            return BadRequest(new { error = "invalid_request", error_description = "device_code is required." });

        // BEST 0.9.11: a code the device authorization endpoint generated. It redeems the registration it was opened
        // for; from here on everything is keyed by that registration's id, which the caller never saw.
        if (deviceAuthorizations.Resolve(deviceCode) is { } registrationId)
            return await RedeemAsync(registrationId);
        // An ADMINISTRATOR'S agent (Synion.Docs#93, slice 3): a code the admin device endpoint generated redeems an admin key.
        if (adminDeviceAuthorizations.Resolve(deviceCode) is { } adminRegistrationId)
            return await RedeemAdminAsync(adminRegistrationId);

        // The older form: the id of a registration the agent opened itself. Anything that is not such an id is an
        // unknown code, and says so the way RFC 8628 does.
        if (!Guid.TryParse(deviceCode, out _))
            return Refused("unknown", "invalid_grant", "unknown device code", new { error = "invalid_grant" });

        // A registration made for a connector is redeemed with its code and PKCE verifier, and one opened at the device
        // authorization endpoint with its device code: never as a bare id.
        if (connectorAuthorizations.Owns(deviceCode) || deviceAuthorizations.Owns(deviceCode) || adminDeviceAuthorizations.Owns(deviceCode))
            return Refused(deviceCode, "invalid_grant", "a registration id offered as a device code", new { error = "invalid_grant" });

        // Poll pacing (§3.5 slow_down) and single use are tracked in-process: the claim is also
        // recorded durably (ClaimRegistration), but the projection lands a beat later and a second
        // exchange in that window must still be refused.
        if (tracker.IsClaimed(deviceCode))
            return Refused(deviceCode, "invalid_grant", "already exchanged", new { error = "invalid_grant", error_description = "This device code was already exchanged. The key was returned once; start a new registration if you lost it." });
        if (!tracker.MayPoll(deviceCode, TimeSpan.FromSeconds(settings.Onboarding.PollIntervalSeconds)))
            return Refused(deviceCode, "slow_down", "polled faster than the interval", new { error = "slow_down", interval = settings.Onboarding.PollIntervalSeconds });

        var (refusal, key, tenantId) = await MintAsync(deviceCode);
        if (refusal is not null) return refusal;

        // The same wait as the device flow's: this key too is used the moment it arrives, by hash at the door.
        return Ok(CredentialBlock(key!, tenantId!, await WaitForKeyAsync(tenantId!, AuthConstants.Sha256Hex(key!))));
    }

    /// <summary>
    /// The answer to a device code this service generated: RFC 6749 §5.1 with the two members BEST adds (tenant_id,
    /// auth_header), in the credential block (<see cref="CredentialBlock"/>).
    /// </summary>
    private async Task<IActionResult> RedeemAsync(string registrationId)
    {
        if (tracker.IsClaimed(registrationId))
            return Refused(registrationId, "invalid_grant", "already exchanged", new { error = "invalid_grant", error_description = "This device code was already exchanged." });
        if (!tracker.MayPoll(registrationId, TimeSpan.FromSeconds(settings.Onboarding.PollIntervalSeconds)))
            return Refused(registrationId, "slow_down", "polled faster than the interval", new { error = "slow_down", interval = settings.Onboarding.PollIntervalSeconds });

        var (refusal, key, tenantId) = await MintAsync(registrationId);
        if (refusal is not null) return refusal;

        var landed = await WaitForKeyAsync(tenantId!, AuthConstants.Sha256Hex(key!));
        return Ok(CredentialBlock(key!, tenantId!, landed));
    }

    /// <summary>
    /// The credential block, as this endpoint answered before 0.9.11 took it away: the key with the rule that comes
    /// with it (<see cref="global::Services.Queries.OnboardingText.KeySecrecy"/> — a secret, never repeated in the
    /// conversation), and both ways to use it — <c>mcp</c>, this connection as an MCP client's configuration, and
    /// <c>http</c>, the surface for direct calls with one header. The consumer decides which it uses; the rule is said
    /// here because the consumer is often a model making the requests itself, with nothing else to tell it.
    /// </summary>
    // ── An administrator's agent: the same exchange, read against the admin registration, the key on the administrator ──

    private async Task<IActionResult> RedeemAdminAsync(string registrationId)
    {
        if (tracker.IsClaimed(registrationId))
            return Refused(registrationId, "invalid_grant", "already exchanged", new { error = "invalid_grant", error_description = "This device code was already exchanged." });
        if (!tracker.MayPoll(registrationId, TimeSpan.FromSeconds(settings.Onboarding.PollIntervalSeconds)))
            return Refused(registrationId, "slow_down", "polled faster than the interval", new { error = "slow_down", interval = settings.Onboarding.PollIntervalSeconds });
        var (refusal, key, adminId) = await MintAdminAsync(registrationId);
        if (refusal is not null) return refusal;
        var landed = await WaitForAdminKeyAsync(adminId!, AuthConstants.Sha256Hex(key!));
        return Ok(AdminCredentialBlock(key!, adminId!, landed));
    }

    private async Task<(IActionResult? Refusal, string? Key, string? AdminId)> MintAdminAsync(string registrationId)
    {
        var (ok, registration) = await dataReader.TryGetAdminRegistrationAsync(registrationId);
        if (!ok)
            return (StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" }), null, null);
        if (registration is null)
            return (Refused(registrationId, "invalid_grant", "no such admin registration", new { error = "invalid_grant" }), null, null);
        switch (registration.EffectiveStatus(DateTime.UtcNow))
        {
            case RegistrationStatus.Pending:
                return (Refused(registrationId, "authorization_pending", "pending", new { error = "authorization_pending", interval = settings.Onboarding.PollIntervalSeconds }), null, null);
            case RegistrationStatus.Expired:
                return (Refused(registrationId, "expired_token", "expired", new { error = "expired_token" }), null, null);
            case RegistrationStatus.Denied:
                return (Refused(registrationId, "access_denied", "denied", new { error = "access_denied" }), null, null);
            case RegistrationStatus.Claimed:
                tracker.MarkClaimed(registrationId);
                return (Refused(registrationId, "invalid_grant", "claimed", new { error = "invalid_grant" }), null, null);
            case RegistrationStatus.Approved:
                break;
            default:
                return (Refused(registrationId, "invalid_grant", $"status {registration.Status}", new { error = "invalid_grant" }), null, null);
        }
        if (string.IsNullOrWhiteSpace(registration.AdminId))
        {
            logger.LogError("An approved admin registration names no administrator — refusing to mint");
            return (Refused(registrationId, "invalid_grant", "approved without an administrator", new { error = "invalid_grant" }), null, null);
        }
        if (!tracker.TryClaim(registrationId))
            return (Refused(registrationId, "invalid_grant", "claimed by a concurrent exchange", new { error = "invalid_grant" }), null, null);
        var key = MintKey();
        var claim = new CloudEventRequest
        {
            Id = Guid.NewGuid().ToString(),
            Type = "ClaimAdminRegistration",
            Source = new Uri("accounting", UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri("claim-admin-registration/1.0", UriKind.Relative),
            Data = new JsonObject
            {
                ["CorrelationId"] = registration.Id,
                ["AdminId"] = registration.AdminId,
                ["AdminEmail"] = registration.Email,
                ["KeyHash"] = AuthConstants.Sha256Hex(key),
                ["KeyLabel"] = registration.AgentLabel
            }
        };
        try
        {
            await cloudEventsHandler.Process(claim);
        }
        catch (Exception ex)
        {
            tracker.Release(registrationId);
            logger.LogError(ex, "ClaimAdminRegistration could not be dispatched");
            return (StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" }), null, null);
        }
        logger.LogInformation("Token exchange: an admin key was issued (label length {Len})", registration.AgentLabel.Length);
        return (null, key, registration.AdminId);
    }

    /// <summary>The hash lands on the administrator a beat after the claim; the key is used the moment it arrives, by hash at the door.</summary>
    private async Task<bool> WaitForAdminKeyAsync(string adminId, string hash)
    {
        for (var i = 0; i < 40; i++)
        {
            var (found, administrator) = await dataReader.TryFindAdministratorByKeyHashAsync(hash);
            if (found && administrator is not null && string.Equals(administrator.Id, adminId, StringComparison.Ordinal)) return true;
            await Task.Delay(500);
        }
        return false;
    }

    private object AdminCredentialBlock(string key, string adminId, bool hashLanded)
    {
        var origin = $"{Request.Scheme}://{Request.Host}";
        var endpoint = $"{origin}/api/best/tenants/{settings.PlatformTenantId}";
        return new
        {
            access_token = key,
            token_type = "apikey",
            auth_header = AuthConstants.ApiKeyHeaderName,
            admin_id = adminId,
            tenant_id = settings.PlatformTenantId,
            endpoint,
            manifest = $"{origin}/.well-known/best/admin",
            ready_check = $"{endpoint}/queries/list-open-support-threads",
            note = global::Services.Queries.OnboardingText.KeySecrecy +
                   (hashLanded ? "" : " It may answer 401 for a few seconds while its hash lands - retry ready_check.") +
                   " This is an ADMINISTRATOR'S key: it opens the admin lane on the platform tenant's route - every account's support inbox, the administrators' own agents - and no account's own surface. MAKE IT LAST: write the mcp entry below into the MCP configuration of the client you are running in, from the answer you saved, never by pasting the key; tell the administrator to restart the client. " +
                   global::Services.Queries.OnboardingText.ClientConfigurations +
                   $" For the rest of this conversation call the service directly with the key in the {AuthConstants.ApiKeyHeaderName} header; start with GET {endpoint}/queries to see what the lane offers.",
            mcp = new
            {
                mcpServers = new Dictionary<string, object>
                {
                    // Named apart from an account's entry (the host alone): an administrator who also has an account keeps both.
                    ["admin." + Request.Host.Value] = new
                    {
                        command = "npx",
                        args = new[] { "-y", "@behavioralstate/best-mcp" },
                        env = new Dictionary<string, string>
                        {
                            ["BEST_SYNION_BASE_URL"] = $"{origin}/api/best",
                            ["BEST_SYNION_API_KEY"] = key,
                            ["BEST_SYNION_TENANT_ID"] = settings.PlatformTenantId,
                            ["BEST_SYNION_AUTH_TYPE"] = "apikey"
                        }
                    }
                }
            },
            http = new
            {
                header = $"{AuthConstants.ApiKeyHeaderName}: <access_token>",
                commands = $"{endpoint}/commands",
                queries = $"{endpoint}/queries",
                example_query = $"curl {endpoint}/queries/list-open-support-threads -H \"{AuthConstants.ApiKeyHeaderName}: <access_token>\""
            }
        };
    }

    private object CredentialBlock(string key, string tenantId, bool hashLanded)
    {
        var origin = $"{Request.Scheme}://{Request.Host}";
        var endpoint = $"{origin}/api/best/tenants/{tenantId}";
        return new
        {
            access_token = key,
            token_type = "apikey",
            auth_header = AuthConstants.ApiKeyHeaderName,
            tenant_id = tenantId,
            endpoint,
            manifest = $"{origin}/.well-known/best/{tenantId}",
            ready_check = $"{endpoint}/queries/get-tenant-profile",
            note = global::Services.Queries.OnboardingText.KeySecrecy +
                   (hashLanded ? "" : " It may answer 401 for a few seconds while its hash lands - retry ready_check.") +
                   // Measured 2026-09-24: offered "one of two ways", every plain assistant took http and the connection died with
                   // the conversation. So: first make it last, then work over http for the rest of this conversation.
                   " Now do two things, in this order. FIRST, MAKE IT LAST: write the `mcp` entry below, under the name the person " +
                   "gave this service (the entry is named after this host, for when they gave none), into the MCP configuration " +
                   "of the client you are running in - from the answer you saved, never by pasting the key or putting it in a " +
                   "command line - and tell the person to restart the client: from then on this service is a set of tools in every " +
                   "conversation, and this sign-in is never repeated. " +
                   global::Services.Queries.OnboardingText.ClientConfigurations +
                   " SECOND, for the rest of THIS conversation, call the service directly as `http` below describes, with the key in " +
                   "one header read from where you saved it. " +
                   $"Then welcome the person: follow GET {endpoint}/workflows/io.synion.workflows.welcome; the other recipes are at {endpoint}/workflows.",
            mcp = new
            {
                // The entry is the GENERIC reference server, @behavioralstate/best-mcp, run by the client with the key in its
                // environment: what every MCP client runs, what worked before 2026-09-21, and what Copilot proved it writes
                // (2026-09-24, ~/.copilot/mcp-config.json) once told WHERE its configuration is. `remote` is the same surface
                // through this service's hosted door (McpController), for a client that cannot run a local server.
                note = "MAKE IT LAST: write the entry in mcpServers below, under the name the person gave this service, into the MCP configuration of the client you are running in, from the answer you saved and never by pasting the key or putting it in a command line; then tell the person to restart the client. The whole surface then appears as tools, in this and every later conversation. " +
                       global::Services.Queries.OnboardingText.ClientConfigurations +
                       " The entry runs the reference server @behavioralstate/best-mcp with npx (Node 18+); a client that cannot run a local server uses `remote` below instead, the same surface over HTTP. If you cannot write to your client's configuration, say so and show the person the entry with the key left out.",
                mcpServers = new Dictionary<string, object>
                {
                    // 0.9.15: named after this host, so another service's (or tenant's) entry never shares its name.
                    [Request.Host.Value] = new
                    {
                        command = "npx",
                        args = new[] { "-y", "@behavioralstate/best-mcp" }, // the scoped package: `npx best-mcp` resolves nothing on npm
                        env = new Dictionary<string, string>
                        {
                            ["BEST_SYNION_BASE_URL"] = $"{origin}/api/best",
                            ["BEST_SYNION_API_KEY"] = key,
                            ["BEST_SYNION_TENANT_ID"] = tenantId,
                            ["BEST_SYNION_AUTH_TYPE"] = "apikey"
                        }
                    }
                },
                // A placeholder, filled from the saved answer: the key is written in this answer exactly twice, as before.
                remote = settings.Connector.Enabled
                    ? new { type = "http", url = origin + ConnectorAuthController.McpPath, headers = new Dictionary<string, string> { [AuthConstants.ApiKeyHeaderName] = "<access_token>" } }
                    : null
            },
            http = new
            {
                note = "For clients WITHOUT MCP (a browser-based assistant, a script): every call is plain HTTPS with one header, the key read from where you saved it and never written into the command. Catalogues and schemas are self-describing; a command is a CloudEvent POST, a query is a GET.",
                header = $"{AuthConstants.ApiKeyHeaderName}: <access_token>",
                commands = $"{endpoint}/commands",
                queries = $"{endpoint}/queries",
                workflows = $"{endpoint}/workflows",
                example_query = $"curl {endpoint}/queries/get-tenant-profile -H \"{AuthConstants.ApiKeyHeaderName}: <access_token>\"",
                example_command = $"curl -X POST {endpoint}/commands -H \"{AuthConstants.ApiKeyHeaderName}: <access_token>\" -H \"Content-Type: application/cloudevents+json\" -d '{{\"specversion\":\"1.0\",\"id\":\"<uuid>\",\"source\":\"<your-agent>\",\"type\":\"StartProject\",\"dataschema\":\"{endpoint}/commands/start-project/1.0\",\"data\":{{\"CorrelationId\":\"<uuid>\",\"TenantId\":\"{tenantId}\",\"Name\":\"<project name>\"}}}}'",
                docs = $"{origin}/docs"
            }
        };
    }

    /// <summary>
    /// A refused token poll, logged with its RFC 8628 reason exactly and what led to it, so that a client polling without end
    /// can be read from the logs: an approval that never arrived, a client faster than the interval, a code exchanged already.
    /// The code is logged as a one-way handle (a hash prefix), never in clear: on the older flow the registration's id IS the
    /// device code, a bearer secret.
    /// </summary>
    private BadRequestObjectResult Refused(string code, string reason, string because, object body)
    {
        var handle = code == "unknown" ? code : AuthConstants.Sha256Hex(code)[..12];
        logger.LogInformation("Token endpoint: {Reason} for registration {RegistrationHandle}: {Because}", reason, handle, because);
        return BadRequest(body);
    }

    // ── authorization_code (the hosted MCP endpoint's connector) ─────────────

    private async Task<IActionResult> AuthorizationCodeAsync(string? code, string? codeVerifier, string? clientId, string? redirectUri)
    {
        var grant = connectorAuthorizations.Redeem(code);
        // One answer for unknown, spent, expired, another client's, another redirect's and a wrong verifier (RFC 6749 §5.2).
        if (grant is null || !string.Equals(grant.ClientId, clientId, StringComparison.Ordinal)
            || !string.Equals(grant.RedirectUri, redirectUri, StringComparison.Ordinal) || !Pkce.Verify(codeVerifier, grant.CodeChallenge))
            return BadRequest(new { error = "invalid_grant" });

        var (refusal, key, tenantId) = await MintAsync(grant.RegistrationId);
        if (refusal is not null)
        {
            // Ours to fix, not the connector's: the same code may be tried again.
            if (refusal is ObjectResult { StatusCode: StatusCodes.Status503ServiceUnavailable }) connectorAuthorizations.Restore(code!, grant);
            // The device flow's own words (authorization_pending, expired_token) are not this grant's (RFC 6749 §5.2).
            return refusal is ObjectResult { StatusCode: StatusCodes.Status400BadRequest } ? BadRequest(new { error = "invalid_grant" }) : refusal;
        }

        // A connector's 401 reads as "sign in again", and it has nobody to tell to retry.
        await WaitForKeyAsync(tenantId!, AuthConstants.Sha256Hex(key!));
        return Ok(new { access_token = ConnectorAccessToken.Compose(tenantId!, key!), token_type = "Bearer", scope = ConnectorAuthController.Scope });
    }

    /// <summary>
    /// The consumer uses the key the moment it has it. Its hash lands in the store a beat after minting (the GET
    /// authentication reads), and the search that finds a tenant BY hash (the hosted door, the tenants root) one
    /// refresh (~1 s) behind that. Both are waited for here, once, at issuance - rather than handing over a key that
    /// answers 401 for its first seconds, or making every unknown key elsewhere pay a retry (measured 2026-09-24: /mcp
    /// answered 401 to a key the tenant path already accepted). True when the GET sees the key; the search catches up
    /// on its own if it has not by then.
    /// </summary>
    private async Task<bool> WaitForKeyAsync(string tenantId, string hash)
    {
        var landed = false;
        for (var i = 0; i < 40 && !(landed = await dataReader.TryValidateApiKeyAsync(tenantId, hash)); i++)
            await Task.Delay(500);
        if (!landed) return false;
        for (var i = 0; i < 6; i++)
        {
            var (found, byHash) = await dataReader.TryFindTenantByApiKeyHashAsync(hash);
            if (found && string.Equals(byHash, tenantId, StringComparison.Ordinal)) break;
            await Task.Delay(500);
        }
        return true;
    }

    // ── the key itself: one approved registration, one key, once ─────────────

    private async Task<(IActionResult? Refusal, string? Key, string? TenantId)> MintAsync(string deviceCode)
    {
        var (ok, registration) = await dataReader.TryGetRegistrationAsync(deviceCode);
        if (!ok)
            return (StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" }), null, null);
        // Unknown and gone are indistinguishable on purpose: the id is the secret, and this endpoint
        // must not confirm which ids exist.
        if (registration is null)
            return (Refused(deviceCode, "invalid_grant", "no such registration", new { error = "invalid_grant" }), null, null);

        switch (registration.EffectiveStatus(DateTime.UtcNow))
        {
            case RegistrationStatus.Pending:
                return (Refused(deviceCode, "authorization_pending", "pending", new { error = "authorization_pending", interval = settings.Onboarding.PollIntervalSeconds }), null, null);
            case RegistrationStatus.Expired:
                return (Refused(deviceCode, "expired_token", "expired", new { error = "expired_token" }), null, null);
            case RegistrationStatus.Denied:
                return (Refused(deviceCode, "access_denied", "denied", new { error = "access_denied" }), null, null);
            case RegistrationStatus.Claimed:
                tracker.MarkClaimed(deviceCode);
                return (Refused(deviceCode, "invalid_grant", "claimed", new { error = "invalid_grant" }), null, null);
            case RegistrationStatus.Approved:
                break;
            default:
                return (Refused(deviceCode, "invalid_grant", $"status {registration.Status}", new { error = "invalid_grant" }), null, null);
        }

        if (string.IsNullOrWhiteSpace(registration.TenantId))
        {
            logger.LogError("An approved registration names no tenant — refusing to mint");
            return (Refused(deviceCode, "invalid_grant", "approved without a tenant", new { error = "invalid_grant" }), null, null);
        }

        // A closed account takes no key. Refused before the code is claimed, in RFC 8628's own word for a refusal: the
        // polling stops, and the account records nothing either way (the Accounting component refuses the key too).
        var (profileRead, profile) = await dataReader.TryGetUserProfileAsync(registration.TenantId);
        if (!profileRead)
            return (StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" }), null, null);
        if (profile?.ClosedAt is not null)
            return (Refused(deviceCode, "access_denied", "the account is closed",
                new { error = "access_denied", error_description = "This account is closed, so it takes no new key." }), null, null);

        // First writer wins: mark before minting so a concurrent second exchange is refused.
        if (!tracker.TryClaim(deviceCode))
            return (Refused(deviceCode, "invalid_grant", "claimed by a concurrent exchange", new { error = "invalid_grant" }), null, null);

        var key = MintKey();
        var hash = AuthConstants.Sha256Hex(key);
        var tenantId = registration.TenantId;

        var claim = new CloudEventRequest
        {
            Id = Guid.NewGuid().ToString(),
            Type = "ClaimRegistration",
            Source = new Uri("accounting", UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri("claim-registration/1.0", UriKind.Relative),
            Data = new JsonObject
            {
                ["CorrelationId"] = registration.Id,
                ["TenantId"] = tenantId,
                ["KeyHash"] = hash,
                ["KeyLabel"] = registration.AgentLabel
            }
        };
        try
        {
            await cloudEventsHandler.Process(claim);
        }
        catch (Exception ex)
        {
            // The key never left the process: release the claim so the agent can retry.
            tracker.Release(deviceCode);
            logger.LogError(ex, "ClaimRegistration could not be dispatched for tenant '{TenantId}'", tenantId);
            return (StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" }), null, null);
        }

        logger.LogInformation("Token exchange: API key issued for tenant '{TenantId}' (label length {Len})", tenantId, registration.AgentLabel.Length);
        return (null, key, tenantId);
    }

    /// <summary>A URL-safe 22-character key from 128 random bits — the same shape the account page mints.</summary>
    private static string MintKey() =>
        Convert.ToBase64String(Guid.NewGuid().ToByteArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// In-process device-code bookkeeping: poll pacing (RFC 8628 slow_down) and single-use claims.
/// Single-replica state — the durable single-use guard is the Registering aggregate's own
/// "claim only once" invariant; this closes the window before that projection lands.
/// </summary>
public sealed class DeviceCodeTracker
{
    private readonly ConcurrentDictionary<string, DateTime> _lastPoll = new();
    private readonly ConcurrentDictionary<string, byte> _claimed = new();

    public bool MayPoll(string deviceCode, TimeSpan interval)
    {
        var now = DateTime.UtcNow;
        var allowed = true;
        _lastPoll.AddOrUpdate(deviceCode, now, (_, last) =>
        {
            if (now - last < interval) { allowed = false; return last; }
            return now;
        });
        return allowed;
    }

    public bool IsClaimed(string deviceCode) => _claimed.ContainsKey(deviceCode);
    public bool TryClaim(string deviceCode) => _claimed.TryAdd(deviceCode, 0);
    public void MarkClaimed(string deviceCode) => _claimed.TryAdd(deviceCode, 0);
    public void Release(string deviceCode) => _claimed.TryRemove(deviceCode, out _);
}
