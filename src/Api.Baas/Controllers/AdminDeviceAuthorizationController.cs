using Api.Baas.Auth;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Text.Json.Nodes;

namespace Api.Baas.Controllers;

/// <summary>
/// RFC 8628 for an ADMINISTRATOR'S agent (Synion.Docs#93, slice 3): the admin manifest's deviceAuthorizationUrl. The same
/// shape as <see cref="DeviceAuthorizationController"/> - the agent asks, the service mints the device code and the
/// Accounting component the user code, the person approves in a browser - with the person an administrator on the admin
/// site, and the key, once claimed at the token endpoint, an admin key for the admin lane. Named only by the admin
/// manifest, never by the tenant one.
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
        if (label.Length == 0) label = client;
        if (label.Length > LabelLength) label = label[..LabelLength];
        var registrationId = Guid.NewGuid().ToString();
        try
        {
            await cloudEventsHandler.Process(new CloudEventRequest
            {
                Id = Guid.NewGuid().ToString(),
                Type = "RequestAdminRegistration",
                Source = new Uri("accounting", UriKind.Relative),
                DataContentType = "application/json",
                DataSchema = new Uri("request-admin-registration/1.0", UriKind.Relative),
                Data = new JsonObject { ["CorrelationId"] = registrationId, ["AgentLabel"] = label }
            }, sender: global::Services.CommandSenders.From(User));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RequestAdminRegistration could not be dispatched for an admin device authorization request");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        }
        AdminRegistrationDto? made = null;
        for (var i = 0; i < 40 && made is null; i++)
        {
            await Task.Delay(i == 0 ? 150 : 500);
            var (ok, found) = await dataReader.TryGetAdminRegistrationAsync(registrationId);
            if (ok && found is { UserCode.Length: > 0 }) made = found;
        }
        if (made is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        var deviceCode = authorizations.Begin(registrationId, made.ExpiresAt);
        var verificationUri = settings.Onboarding.AdminVerificationUri;
        var origin = $"{Request.Scheme}://{Request.Host}";
        logger.LogInformation("Admin device authorization: a registration was opened for client '{Client}' (label length {Len})", client, label.Length);
        return Ok(new
        {
            device_code = deviceCode,
            user_code = made.UserCode,
            verification_uri = verificationUri,
            verification_uri_complete = $"{verificationUri}{(verificationUri.Contains('?') ? "&" : "?")}code={Uri.EscapeDataString(made.UserCode)}",
            expires_in = Math.Max(1, (int)(made.ExpiresAt - DateTime.UtcNow).TotalSeconds),
            interval = settings.Onboarding.PollIntervalSeconds,
            note = global::Services.Queries.SignInGuidance.Device,
            then = new
            {
                note = "This is an ADMINISTRATOR'S registration: the person approving you must be an administrator of this service, signed in on the admin site the link opens. Save the token answer outside the project, in your home folder. When it arrives, write the entry below into the MCP configuration of the client you are running in, with <access_token> filled in from the saved answer by a script, never by pasting the key; then tell the administrator to restart the client. The key opens the admin lane: every account's support inbox and the administrators' own agents, on the platform tenant's route, and no account's own surface. " +
                       global::Services.Queries.OnboardingText.ClientConfigurations,
                mcpServers = new Dictionary<string, object>
                {
                    // Named apart from an account's entry (which is the host alone): an administrator with an account keeps both.
                    ["admin." + Request.Host.Value] = new
                    {
                        command = "npx",
                        args = new[] { "-y", "@behavioralstate/best-mcp" },
                        env = new Dictionary<string, string> { ["BEST_SYNION_BASE_URL"] = $"{origin}/api/best", ["BEST_SYNION_API_KEY"] = "<access_token>", ["BEST_SYNION_TENANT_ID"] = settings.PlatformTenantId, ["BEST_SYNION_AUTH_TYPE"] = "apikey" }
                    }
                }
            }
        });
    }

    private static string Clean(string? value) =>
        value is null ? "" : new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
}
