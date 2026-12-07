using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Windlet.Api.Auth;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Api.Controllers;

/// <summary>
/// The BEST token endpoint (<c>authentication.tokenUrl</c>), an RFC 6749 token endpoint with two grants:
/// <b>client_credentials</b> (BEST 0.9.8): exchanges the long-lived account key for a short-lived READ-ONLY token a
/// header-constrained client may carry as <c>?access_token=</c>.
/// <b>urn:ietf:params:oauth:grant-type:device_code</b> (RFC 8628 §3.4): the last step of agent registration. Once the person
/// has approved on the activation page, this mints the account's key, sends only its hash to Windlet.Accounting
/// (claim-registration) and, once the account opens with it, returns the plaintext ONCE with the tenant id and the credential block. Pending / expired / denied / claimed answer the RFC 8628
/// §3.5 codes. The same grant redeems an ADMINISTRATOR's agent's device code (the admin device flow, Windlet.Ui#29): an admin key,
/// on the administrator's own stream (claim-admin-registration).
/// Wire shape is RFC 6749/8628, not the BEST error envelope. Every response is no-store; the request body is never logged.
/// </summary>
[AllowAnonymous]
[ApiController]
public class BestAuthController(
    IDataReader dataReader,
    ICloudEventsHandler cloudEventsHandler,
    DeviceCodeTracker tracker,
    DeviceAuthorizations deviceAuthorizations,
    AdminDeviceAuthorizations adminDeviceAuthorizations,
    KeyUses keyUses,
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
        [FromForm(Name = "device_code")] string? deviceCode)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        return grantType switch
        {
            "client_credentials" => await ClientCredentialsAsync(clientId, clientSecret),
            DeviceCodeGrant => await DeviceCodeAsync(deviceCode),
            _ => BadRequest(new { error = "unsupported_grant_type", error_description = $"grant_type must be {DeviceCodeGrant} (with device_code and client_id), or client_credentials (client_id = the tenant id, client_secret = its key) for a read-only token." })
        };
    }

    private async Task<IActionResult> ClientCredentialsAsync(string? clientId, string? clientSecret)
    {
        if (string.IsNullOrWhiteSpace(settings.BestAuth.TokenSigningSecret)) return NotFound();
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            return BadRequest(new { error = "invalid_request" });
        bool valid;
        var hash = AuthConstants.Sha256Hex(clientSecret);
        try { valid = await dataReader.TryValidateApiKeyAsync(clientId, hash); }
        catch (PlatformUnavailableException) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" }); }
        if (!valid)
            return Unauthorized(new { error = "invalid_client" });
        _ = keyUses.Note(clientId, hash);
        var ttl = TimeSpan.FromSeconds(Math.Max(60, settings.BestAuth.TokenTtlSeconds));
        var token = BestAccessToken.Issue(clientId, ttl, settings.BestAuth.TokenSigningSecret, DateTimeOffset.UtcNow);
        logger.LogInformation("BEST token exchange: issued a {TtlSeconds}s read-only token", (int)ttl.TotalSeconds);
        return Ok(new { access_token = token, token_type = "Bearer", expires_in = (int)ttl.TotalSeconds, scope = "read" });
    }

    private async Task<IActionResult> DeviceCodeAsync(string? deviceCode)
    {
        if (string.IsNullOrWhiteSpace(deviceCode))
            return BadRequest(new { error = "invalid_request", error_description = "device_code is required." });
        if (deviceAuthorizations.Resolve(deviceCode) is not { } registrationId)
            return adminDeviceAuthorizations.Resolve(deviceCode) is { } adminRegistrationId
                ? await AdminDeviceCodeAsync(adminRegistrationId)
                : Refused("unknown", "invalid_grant", "unknown device code", new { error = "invalid_grant" });
        if (tracker.IsClaimed(registrationId))
            return Refused(registrationId, "invalid_grant", "already exchanged", new { error = "invalid_grant", error_description = "This device code was already exchanged. The key was returned once; start a new registration if you lost it." });
        if (!tracker.MayPoll(registrationId, TimeSpan.FromSeconds(settings.Onboarding.PollIntervalSeconds)))
            return Refused(registrationId, "slow_down", "polled faster than the interval", new { error = "slow_down", interval = settings.Onboarding.PollIntervalSeconds });

        var (ok, registration) = await dataReader.TryGetRegistrationAsync(registrationId);
        if (!ok) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        if (registration is null) return Refused(registrationId, "invalid_grant", "no such registration", new { error = "invalid_grant" });
        switch (registration.EffectiveStatus(DateTime.UtcNow))
        {
            case RegistrationStatus.Pending:
                return Refused(registrationId, "authorization_pending", "pending", new { error = "authorization_pending", interval = settings.Onboarding.PollIntervalSeconds });
            case RegistrationStatus.Expired:
                return Refused(registrationId, "expired_token", "expired", new { error = "expired_token" });
            case RegistrationStatus.Denied:
                return Refused(registrationId, "access_denied", "denied", new { error = "access_denied" });
            case RegistrationStatus.Claimed when tracker.Issuing(registrationId) is null:
                tracker.MarkClaimed(registrationId);
                return Refused(registrationId, "invalid_grant", "claimed", new { error = "invalid_grant" });
            case RegistrationStatus.Claimed:
            case RegistrationStatus.Approved:
                break;
            default:
                return Refused(registrationId, "invalid_grant", $"status {registration.Status}", new { error = "invalid_grant" });
        }
        if (string.IsNullOrWhiteSpace(registration.TenantId))
        {
            logger.LogError("An approved registration names no tenant — refusing to mint");
            return Refused(registrationId, "invalid_grant", "approved without a tenant", new { error = "invalid_grant" });
        }
        var tenantId = registration.TenantId;

        var (profileRead, account) = await dataReader.TryGetAccountAsync(tenantId);
        if (!profileRead) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        if (account?.ClosedAt is not null)
        {
            if (tracker.Issuing(registrationId) is { } held) tracker.Abandon(registrationId, held);
            return Refused(registrationId, "access_denied", "the account is closed", new { error = "access_denied", error_description = "This account is closed, so it takes no new key." });
        }

        // A key already on its way (an earlier poll timed out, or its caller went away): this poll collects it, never a second one.
        if (tracker.Issuing(registrationId) is { } issuing)
        {
            // Filled up before its claim landed: Accounting recorded nothing and the registration stays approved, so nothing is coming.
            if (account?.HoldsMostKeys == true && !account.OpensWith(AuthConstants.Sha256Hex(issuing)))
            {
                tracker.Abandon(registrationId, issuing);
                return Refused(registrationId, "access_denied", "the account holds the most keys", new { error = "access_denied", error_description = Account.KeysFull });
            }
            return await HandOverAsync(registrationId, issuing, tenantId, registration);
        }

        // Approval refuses this first; an account that filled up since is told here, and the registration stays approved.
        if (account?.HoldsMostKeys == true)
            return Refused(registrationId, "access_denied", "the account holds the most keys", new { error = "access_denied", error_description = Account.KeysFull });

        // First writer wins: the key is held before its claim is sent, so a concurrent exchange waits for this one's.
        var key = Windlet.Services.Platform.Keys.Mint();
        if (!tracker.TryBegin(registrationId, key))
            return Pending(registrationId, "a concurrent exchange is issuing the key");
        try
        {
            await cloudEventsHandler.Process(new CloudEventRequest
            {
                Id = Guid.NewGuid().ToString(),
                Type = "ClaimRegistration",
                Source = new Uri("platform", UriKind.Relative),
                DataContentType = "application/json",
                DataSchema = new Uri("claim-registration/1.0", UriKind.Relative),
                Data = new JsonObject
                {
                    ["CorrelationId"] = registration.Id,
                    ["TenantId"] = tenantId,
                    ["KeyHash"] = AuthConstants.Sha256Hex(key),
                    ["KeyLabel"] = registration.AgentLabel
                }
            });
        }
        catch (Exception ex)
        {
            tracker.Abandon(registrationId, key);
            logger.LogError(ex, "ClaimRegistration could not be dispatched");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        }
        return await HandOverAsync(registrationId, key, tenantId, registration);
    }

    /// <summary>
    /// The key is handed over once the account opens with it and the tenants root finds it. Past the bound the key stays held
    /// (as it does when the caller goes away): the claim is in Accounting's queue, so the next poll waits for the same key, and
    /// no second claim is ever sent that could leave the account with a key nobody holds.
    /// </summary>
    private async Task<IActionResult> HandOverAsync(string registrationId, string key, string tenantId, Registration registration)
    {
        var hash = AuthConstants.Sha256Hex(key);
        if (!await Settle.UntilAsync(() => KeyLandedAsync(tenantId, hash), TimeSpan.FromSeconds(Math.Max(1, settings.SettleSeconds)), HttpContext.RequestAborted))
        {
            // Claimed, and the account, read whole, changed after the claim and still does not open with the key: the key went
            // before it was collected (or was never recorded), so no poll will ever collect it. A read that failed, or an account
            // whose fold has not reached the claim yet, proves nothing: the next poll waits again. The registration was read
            // claimed at the start of a poll after the one that sent the claim, and this poll settled too, so the claim is at
            // least two bounds old here: a fact stamped after it but folded first is followed by the claim's own key at once.
            if (registration.EffectiveStatus(DateTime.UtcNow) == RegistrationStatus.Claimed && registration.ClaimedAt is { } claimedAt
                && await dataReader.TryGetAccountAsync(tenantId) is (true, { } now) && !now.OpensWith(hash) && now.ChangedAt > claimedAt)
            {
                tracker.Abandon(registrationId, key);
                tracker.MarkClaimed(registrationId);
                return Refused(registrationId, "invalid_grant", "claimed with a key the account does not open with", new
                {
                    error = "invalid_grant",
                    error_description = "This device code was exchanged, but the account does not open with the key it was exchanged for (it was revoked first). Start a new registration."
                });
            }
            logger.LogWarning("Token exchange: the claimed key did not reach the store within {Seconds}s; the next poll collects it", settings.SettleSeconds);
            return Pending(registrationId, "approved; the key is being issued");
        }
        if (!tracker.TryHandOver(registrationId, key))
            return Refused(registrationId, "invalid_grant", "handed over to a concurrent exchange", new { error = "invalid_grant" });
        logger.LogInformation("Token exchange: an agent key was issued (label length {Len})", registration.AgentLabel.Length);
        return Ok(CredentialBlock(key, tenantId, registration));
    }

    private async Task<bool> KeyLandedAsync(string tenantId, string hash)
    {
        try
        {
            return await dataReader.TryValidateApiKeyAsync(tenantId, hash)
                   && (await dataReader.TryFindTenantByApiKeyHashAsync(hash)) is (true, var found) && found == tenantId;
        }
        catch (PlatformUnavailableException)
        {
            return false;
        }
    }

    /// <summary>
    /// An administrator's agent collects its admin key: the same RFC 8628 answers and the same one-key-per-registration
    /// bookkeeping as an account's, the key recorded on the approving administrator's own stream, and only while they are an
    /// administrator (the list is read at every redemption, as at every request).
    /// </summary>
    private async Task<IActionResult> AdminDeviceCodeAsync(string registrationId)
    {
        if (tracker.IsClaimed(registrationId))
            return Refused(registrationId, "invalid_grant", "already exchanged", new { error = "invalid_grant", error_description = "This device code was already exchanged. The key was returned once; start a new registration if you lost it." });
        if (!tracker.MayPoll(registrationId, TimeSpan.FromSeconds(settings.Onboarding.PollIntervalSeconds)))
            return Refused(registrationId, "slow_down", "polled faster than the interval", new { error = "slow_down", interval = settings.Onboarding.PollIntervalSeconds });

        var (ok, registration) = await dataReader.TryGetAdminRegistrationAsync(registrationId);
        if (!ok) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        if (registration is null) return Refused(registrationId, "invalid_grant", "no such admin registration", new { error = "invalid_grant" });
        switch (registration.EffectiveStatus(DateTime.UtcNow))
        {
            case RegistrationStatus.Pending:
                return Refused(registrationId, "authorization_pending", "pending", new { error = "authorization_pending", interval = settings.Onboarding.PollIntervalSeconds });
            case RegistrationStatus.Expired:
                return Refused(registrationId, "expired_token", "expired", new { error = "expired_token" });
            case RegistrationStatus.Denied:
                return Refused(registrationId, "access_denied", "denied", new { error = "access_denied" });
            case RegistrationStatus.Claimed when tracker.Issuing(registrationId) is null:
                tracker.MarkClaimed(registrationId);
                return Refused(registrationId, "invalid_grant", "claimed", new { error = "invalid_grant" });
            // An approval left unclaimed past the device code's life mints nothing: forget-apikey then ends every key the approver held.
            case RegistrationStatus.Approved when DateTime.UtcNow >= registration.ExpiresAt && tracker.Issuing(registrationId) is null:
                return Refused(registrationId, "expired_token", "approved, unclaimed past its expiry", new { error = "expired_token" });
            case RegistrationStatus.Claimed:
            case RegistrationStatus.Approved:
                break;
            default:
                return Refused(registrationId, "invalid_grant", $"status {registration.Status}", new { error = "invalid_grant" });
        }
        if (string.IsNullOrWhiteSpace(registration.AdminId))
        {
            logger.LogError("An approved admin registration names no administrator — refusing to mint");
            return Refused(registrationId, "invalid_grant", "approved without an administrator", new { error = "invalid_grant" });
        }
        var adminId = registration.AdminId;
        if (!settings.HasAdministrators)
        {
            if (tracker.Issuing(registrationId) is { } held) tracker.Abandon(registrationId, held);
            return Refused(registrationId, "access_denied", "the service has no administrators' project", new { error = "access_denied", error_description = "This service has no administrators any more, so no admin key is issued." });
        }

        if (tracker.Issuing(registrationId) is { } issuing)
            return await HandOverAdminAsync(registrationId, issuing, adminId, registration);

        var key = Windlet.Services.Platform.Keys.Mint();
        if (!tracker.TryBegin(registrationId, key))
            return Pending(registrationId, "a concurrent exchange is issuing the admin key");
        try
        {
            await cloudEventsHandler.Process(new CloudEventRequest
            {
                Id = Guid.NewGuid().ToString(),
                Type = "ClaimAdminRegistration",
                Source = new Uri("platform", UriKind.Relative),
                DataContentType = "application/json",
                DataSchema = new Uri("claim-admin-registration/1.0", UriKind.Relative),
                Data = new JsonObject
                {
                    ["CorrelationId"] = registration.Id,
                    ["AdminId"] = adminId,
                    ["AdminEmail"] = registration.Email,
                    ["KeyHash"] = AuthConstants.Sha256Hex(key),
                    ["KeyLabel"] = registration.AgentLabel
                }
            });
        }
        catch (Exception ex)
        {
            tracker.Abandon(registrationId, key);
            logger.LogError(ex, "ClaimAdminRegistration could not be dispatched");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        }
        return await HandOverAdminAsync(registrationId, key, adminId, registration);
    }

    /// <summary>
    /// The admin key is handed over once the administrator opens with it. Past the bound the key stays held, as an account's
    /// does, unless the registration is claimed and the administrator holds no key or a later one: then the key went before
    /// it was collected (revoked or replaced), and no poll will ever collect it.
    /// </summary>
    private async Task<IActionResult> HandOverAdminAsync(string registrationId, string key, string adminId, AdminRegistration registration)
    {
        var hash = AuthConstants.Sha256Hex(key);
        if (!await Settle.UntilAsync(async () => (await dataReader.TryFindAdministratorByKeyHashAsync(hash)) is (true, { } found) && found.Id == adminId,
                TimeSpan.FromSeconds(Math.Max(1, settings.SettleSeconds)), HttpContext.RequestAborted))
        {
            if (registration.EffectiveStatus(DateTime.UtcNow) == RegistrationStatus.Claimed && registration.ClaimedAt is { } claimedAt
                && await dataReader.TryGetAdministratorsAsync() is (true, var all)
                && all.FirstOrDefault(a => a.Id == adminId) is var now
                && (now is null ? DateTime.UtcNow - claimedAt > 2 * TimeSpan.FromSeconds(Math.Max(1, settings.SettleSeconds)) : !now.OpensWith(hash) && now.KeyCreatedAt > claimedAt))
            {
                tracker.Abandon(registrationId, key);
                tracker.MarkClaimed(registrationId);
                return Refused(registrationId, "invalid_grant", "claimed with a key the administrator does not open with", new
                {
                    error = "invalid_grant",
                    error_description = "This device code was exchanged, but the administrator does not open with the key it was exchanged for (it was revoked or replaced first). Start a new registration."
                });
            }
            logger.LogWarning("Token exchange: the claimed admin key did not reach the store within {Seconds}s; the next poll collects it", settings.SettleSeconds);
            return Pending(registrationId, "approved; the admin key is being issued");
        }
        if (!tracker.TryHandOver(registrationId, key))
            return Refused(registrationId, "invalid_grant", "handed over to a concurrent exchange", new { error = "invalid_grant" });
        logger.LogInformation("Token exchange: an admin key was issued (label length {Len})", registration.AgentLabel.Length);
        return Ok(AdminCredentialBlock(key, adminId));
    }

    /// <summary>The admin credential block: the key, the admin lane it opens, and both ways to use it, named apart from an account's.</summary>
    private object AdminCredentialBlock(string key, string adminId)
    {
        var origin = $"{Request.Scheme}://{Request.Host}";
        var endpoint = $"{origin}/api/best/tenants/{settings.PlatformTenantId}";
        // Named apart from an account's connection: an administrator who also has an account keeps both.
        var name = $"admin.{Request.Host.Value ?? "windlet"}";
        return new Dictionary<string, object?>
        {
            ["access_token"] = key,
            ["token_type"] = "apikey",
            ["auth_header"] = AuthConstants.ApiKeyHeaderName,
            ["name"] = name,
            ["admin_id"] = adminId,
            ["tenant_id"] = settings.PlatformTenantId,
            ["endpoint"] = endpoint,
            ["manifest"] = $"{origin}/.well-known/best/{WellKnownController.AdminManifestId}",
            ["ready_check"] = $"{endpoint}/queries/get-administrators",
            ["note"] = SignInGuidance.Token + SignInGuidance.McpKey +
                       " This is an ADMINISTRATOR'S key: it opens the admin lane on the platform tenant's route and no account's own surface, and only while the administrator who approved you is one. They hold one admin key at a time: approving another agent replaces it." +
                       $" For the rest of this conversation call the service directly as http describes, with the key in one header read from where you saved it; start with GET {endpoint}/queries to see what the lane offers.",
            ["mcp"] = new
            {
                mcpServers = new Dictionary<string, object>
                {
                    [name] = new
                    {
                        command = "npx",
                        args = new[] { "-y", "@behavioralstate/best-mcp" },
                        env = new Dictionary<string, string>
                        {
                            ["BEST_WINDLET_ADMIN_BASE_URL"] = $"{origin}/api/best",
                            ["BEST_WINDLET_ADMIN_API_KEY"] = "<access_token>",
                            ["BEST_WINDLET_ADMIN_TENANT_ID"] = settings.PlatformTenantId,
                            ["BEST_WINDLET_ADMIN_AUTH_TYPE"] = "apikey"
                        }
                    }
                }
            },
            ["http"] = new
            {
                header = $"{AuthConstants.ApiKeyHeaderName}: <access_token>",
                commands = $"{endpoint}/commands",
                queries = $"{endpoint}/queries",
                workflows = $"{endpoint}/workflows"
            }
        };
    }

    private IActionResult Pending(string registrationId, string why) =>
        Refused(registrationId, "authorization_pending", why, new
        {
            error = "authorization_pending",
            error_description = "Approved: the key is being issued. Poll again after the interval with the same device_code.",
            interval = settings.Onboarding.PollIntervalSeconds
        });

    /// <summary>The credential block (BEST Agent Registration): the key with the rule that comes with it, and both ways to use it.</summary>
    private object CredentialBlock(string key, string tenantId, Registration registration)
    {
        var origin = $"{Request.Scheme}://{Request.Host}";
        var endpoint = $"{origin}/api/best/tenants/{tenantId}";
        var name = registration.Connection ?? Request.Host.Value ?? "windlet";
        var block = new Dictionary<string, object?>
        {
            ["access_token"] = key,
            ["token_type"] = "apikey",
            ["auth_header"] = AuthConstants.ApiKeyHeaderName,
            ["name"] = name,
            ["tenant_id"] = tenantId,
            ["endpoint"] = endpoint,
            ["manifest"] = $"{origin}/.well-known/best/{tenantId}",
            ["ready_check"] = $"{endpoint}/queries/get-account",
            ["note"] = SignInGuidance.Token + SignInGuidance.McpKey + SignInGuidance.KeyModel +
                       $" For the rest of this conversation call the service directly as http describes, with the key in one header read from where you saved it; start with GET {endpoint}/workflows/io.windlet.workflows.run-a-job.",
            ["mcp"] = new
            {
                mcpServers = new Dictionary<string, object>
                {
                    [name] = new
                    {
                        command = "npx",
                        args = new[] { "-y", "@behavioralstate/best-mcp" },
                        env = new Dictionary<string, string>
                        {
                            ["BEST_WINDLET_BASE_URL"] = $"{origin}/api/best",
                            ["BEST_WINDLET_API_KEY"] = "<access_token>",
                            ["BEST_WINDLET_TENANT_ID"] = tenantId,
                            ["BEST_WINDLET_AUTH_TYPE"] = "apikey"
                        }
                    }
                }
            },
            ["http"] = new
            {
                header = $"{AuthConstants.ApiKeyHeaderName}: <access_token>",
                commands = $"{endpoint}/commands",
                queries = $"{endpoint}/queries",
                workflows = $"{endpoint}/workflows",
                events = $"{endpoint}/events"
            }
        };
        if (registration.CredentialLifetime == "session") block["expires_in"] = 8 * 3600;
        return block;
    }

    /// <summary>A refused poll, logged with its RFC 8628 reason and a one-way handle of the registration, never the code.</summary>
    private BadRequestObjectResult Refused(string registrationId, string reason, string because, object body)
    {
        var handle = registrationId == "unknown" ? registrationId : AuthConstants.Sha256Hex(registrationId)[..12];
        logger.LogInformation("Token endpoint: {Reason} for registration {RegistrationHandle}: {Because}", reason, handle, because);
        return BadRequest(body);
    }
}
