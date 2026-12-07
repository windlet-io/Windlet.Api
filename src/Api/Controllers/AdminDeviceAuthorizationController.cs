using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Windlet.Api.Auth;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Api.Controllers;

/// <summary>
/// The admin device authorization endpoint (the admin manifest's <c>authentication.deviceAuthorizationUrl</c>, Windlet.Ui#29): the
/// first half of RFC 8628 for an ADMINISTRATOR's agent, which <see cref="BestAuthController"/>'s device-code grant completes.
/// The admin registration is opened in Windlet.Accounting, and once it shows in the store the agent is answered with a device
/// code, and a short code and a link to the admin site, where an administrator signs in and approves. The device code is
/// signed apart from an account's (<see cref="AdminDeviceAuthorizations"/>). Wire shape is RFC 8628. Every response is no-store.
/// </summary>
[AllowAnonymous]
[ApiController]
public class AdminDeviceAuthorizationController(
    IDataReader dataReader,
    ICloudEventsHandler cloudEventsHandler,
    AdminDeviceAuthorizations authorizations,
    AppSettings settings,
    ILogger<AdminDeviceAuthorizationController> logger) : ControllerBase
{
    public const string DevicePath = "/api/best/admin/auth/device";
    private const int LabelLength = 80;

    /// <summary>What the admin device answer's note adds: who approves here.</summary>
    public const string AdminApprover = " The person who approves you here must be an ADMINISTRATOR of this service, signed in on the admin site the link opens.";

    [HttpPost("~" + DevicePath)]
    [Consumes("application/x-www-form-urlencoded")]
    [EnableRateLimiting("public-write")]
    public async Task<IActionResult> Authorize(
        [FromForm(Name = "client_id")] string? clientId,
        [FromForm(Name = "agent_label")] string? agentLabel = null)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        var client = Clean(clientId);
        if (client.Length == 0)
            return BadRequest(new { error = "invalid_request", error_description = "client_id is required: the name of the software asking (for example best-mcp)." });

        var label = Clean(agentLabel);
        var named = label.Length == 0 ? "client_id" : "agent_label";
        if (label.Length == 0) label = client;
        // Refused, never cut: the administrator approves what the agent asked to be called, whole.
        if (label.Length > LabelLength)
            return BadRequest(new { error = "invalid_request", error_description = $"{named} is at most {LabelLength} characters: it is what the administrator reads when asked to approve. Send a shorter agent_label." });

        if (!authorizations.CanIssue)
        {
            logger.LogError("Admin device authorization: BestAuth:TokenSigningSecret is not set, so no device code can be issued");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        }
        if (!settings.HasAdministrators)
        {
            logger.LogError("Admin device authorization: AdminJwtSettings names no Hanko project of the administrators' own, so nobody could approve an administrator's agent");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable", error_description = "This service has no administrator to approve an admin agent." });
        }

        var registrationId = Guid.NewGuid().ToString();
        try
        {
            await cloudEventsHandler.Process(new CloudEventRequest
            {
                Id = Guid.NewGuid().ToString(),
                Type = "RequestAdminRegistration",
                Source = new Uri("platform", UriKind.Relative),
                DataContentType = "application/json",
                DataSchema = new Uri("request-admin-registration/1.0", UriKind.Relative),
                Data = new JsonObject { ["CorrelationId"] = registrationId, ["AgentLabel"] = label }
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RequestAdminRegistration could not be dispatched for an admin device authorization request");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        }

        // Accounting mints the code the administrator types: answered once the registration is in the store, within the settle bound.
        AdminRegistration? made = null;
        if (!await Settle.UntilAsync(async () => (await dataReader.TryGetAdminRegistrationAsync(registrationId)) is (true, { UserCode.Length: > 0 } r) && (made = r) is not null,
                TimeSpan.FromSeconds(Math.Max(1, settings.SettleSeconds)), HttpContext.RequestAborted))
        {
            logger.LogError("Admin device authorization: the registration did not reach the store within {Seconds}s", settings.SettleSeconds);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        }

        var deviceCode = authorizations.Begin(registrationId);
        var userCode = UserCode.Format(UserCode.Normalize(made!.UserCode));
        var verificationUri = settings.Onboarding.AdminVerificationUri;
        logger.LogInformation("Admin device authorization: a registration was opened for client '{Client}' (label length {Len})", client, label.Length);

        return Ok(new
        {
            device_code = deviceCode,
            user_code = userCode,
            verification_uri = verificationUri,
            verification_uri_complete = $"{verificationUri}{(verificationUri.Contains('?') ? "&" : "?")}code={Uri.EscapeDataString(userCode)}",
            expires_in = Math.Max(1, (int)(made.ExpiresAt - DateTime.UtcNow).TotalSeconds),
            interval = settings.Onboarding.PollIntervalSeconds,
            note = SignInGuidance.Device + AdminApprover
        });
    }

    private static string Clean(string? value) =>
        value is null ? "" : new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
}
