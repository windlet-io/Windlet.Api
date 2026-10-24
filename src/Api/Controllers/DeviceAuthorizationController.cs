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
/// The device authorization endpoint (<c>authentication.deviceAuthorizationUrl</c>), the first half of RFC 8628, which
/// <see cref="BestAuthController"/>'s device-code grant completes. An agent with no credential posts here: the registration is
/// opened in Windlet.Accounting, and once it shows in the store the agent is answered with a device code, and a short code and
/// a link for the person; on that page the person signs
/// in (or signs up) and approves. The device code redeems the registration only with this service's signature on it
/// (<see cref="DeviceAuthorizations"/>). Wire shape is RFC 8628, not the BEST error envelope. Every response is no-store.
/// </summary>
[AllowAnonymous]
[ApiController]
public class DeviceAuthorizationController(
    IDataReader dataReader,
    ICloudEventsHandler cloudEventsHandler,
    DeviceAuthorizations authorizations,
    AppSettings settings,
    ILogger<DeviceAuthorizationController> logger) : ControllerBase
{
    public const string DevicePath = "/api/best/auth/device";
    private const int LabelLength = 80;

    [HttpPost("~" + DevicePath)]
    [Consumes("application/x-www-form-urlencoded")]
    [EnableRateLimiting("public-write")]
    public async Task<IActionResult> Authorize(
        [FromForm(Name = "client_id")] string? clientId,
        [FromForm(Name = "connection")] string? connection = null,
        [FromForm(Name = "agent_label")] string? agentLabel = null,
        [FromForm(Name = "credential_lifetime")] string? credentialLifetime = null)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        var client = Clean(clientId);
        if (client.Length == 0)
            return BadRequest(new { error = "invalid_request", error_description = "client_id is required: the name of the software asking (for example best-mcp)." });
        if (credentialLifetime is not (null or "" or "durable" or "session"))
            return BadRequest(new { error = "invalid_request", error_description = "credential_lifetime is durable or session." });
        var name = Clean(connection);
        if (name.Length > 0 && !SignInGuidance.ConnectionName.IsMatch(name))
            return BadRequest(new { error = "invalid_request", error_description = "connection is one word of lowercase letters, digits and hyphens, starting with a letter or digit, at most 64 characters: acme-payroll-dev." });

        var label = Clean(agentLabel);
        if (label.Length == 0) label = client;
        if (label.Length > LabelLength) label = label[..LabelLength];

        if (!authorizations.CanIssue)
        {
            logger.LogError("Device authorization: BestAuth:TokenSigningSecret is not set, so no device code can be issued");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        }

        var registrationId = Guid.NewGuid().ToString();
        var data = new JsonObject { ["CorrelationId"] = registrationId, ["AgentLabel"] = label, ["CredentialLifetime"] = credentialLifetime is "session" ? "session" : "durable" };
        if (name.Length > 0) data["Connection"] = name;
        try
        {
            await cloudEventsHandler.Process(new CloudEventRequest
            {
                Id = Guid.NewGuid().ToString(),
                Type = "RequestRegistration",
                Source = new Uri("platform", UriKind.Relative),
                DataContentType = "application/json",
                DataSchema = new Uri("request-registration/1.0", UriKind.Relative),
                Data = data
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RequestRegistration could not be dispatched for a device authorization request");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        }

        // Accounting mints the code the person types: answered once the registration is in the store, within the settle bound.
        Registration? made = null;
        if (!await Settle.UntilAsync(async () => (await dataReader.TryGetRegistrationAsync(registrationId)) is (true, { UserCode.Length: > 0 } r) && (made = r) is not null,
                TimeSpan.FromSeconds(Math.Max(1, settings.SettleSeconds)), HttpContext.RequestAborted))
        {
            logger.LogError("Device authorization: the registration did not reach the store within {Seconds}s", settings.SettleSeconds);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        }

        var deviceCode = authorizations.Begin(registrationId);
        var userCode = UserCode.Format(UserCode.Normalize(made!.UserCode));
        var verificationUri = settings.Onboarding.VerificationUri;
        logger.LogInformation("Device authorization: a registration was opened for client '{Client}' (label length {Len})", client, label.Length);

        return Ok(new
        {
            device_code = deviceCode,
            user_code = userCode,
            verification_uri = verificationUri,
            verification_uri_complete = $"{verificationUri}{(verificationUri.Contains('?') ? "&" : "?")}code={Uri.EscapeDataString(userCode)}",
            expires_in = Math.Max(1, (int)(made.ExpiresAt - DateTime.UtcNow).TotalSeconds),
            interval = settings.Onboarding.PollIntervalSeconds,
            note = SignInGuidance.Device
        });
    }

    private static string Clean(string? value) =>
        value is null ? "" : new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
}
