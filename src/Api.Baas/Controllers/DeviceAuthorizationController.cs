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
/// The device authorization endpoint (advertised as <c>authentication.deviceAuthorizationUrl</c>, BEST 0.9.11) — the first
/// half of RFC 8628, which <see cref="BestAuthController"/>'s device-code grant completes. An agent with no credential
/// posts here and is answered AT ONCE with a device code this service generated, and a short code and a link for the
/// person; on that page the person signs in — or signs up — and approves.
///
/// Nothing here is a second way to be approved. It makes the SAME registration request-registration makes and sends the
/// person to the SAME activation page. What changes is who holds what: the registration's id is minted here and stays an
/// identifier, and the secret that redeems it is a random code that was never anybody's id (BEST 0.9.11, Security:
/// identifiers are not secrets).
///
/// Wire shape is RFC 8628, not the BEST error envelope. Every response is no-store.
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
    private const int LabelLength = 80;   // request-registration's own limit

    [HttpPost("~" + DevicePath)]
    [Consumes("application/x-www-form-urlencoded")]
    [EnableRateLimiting("public-write")]
    public async Task<IActionResult> Authorize(
        [FromForm(Name = "client_id")] string? clientId,
        [FromForm(Name = "agent_label")] string? agentLabel = null,
        [FromForm(Name = "credential_lifetime")] string? credentialLifetime = null)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";

        // client_id is the consumer software's own name: caller-declared, never identity (RFC 8628 requires it; BEST pre-registers no clients).
        var client = Clean(clientId);
        if (client.Length == 0)
            return BadRequest(new { error = "invalid_request", error_description = "client_id is required: the name of the software asking (for example best-mcp)." });
        if (credentialLifetime is not (null or "" or "durable" or "session"))
            return BadRequest(new { error = "invalid_request", error_description = "credential_lifetime is durable or session." });

        // What the person reads when asked to approve. An agent that gives no label is named by its software.
        var label = Clean(agentLabel);
        if (label.Length == 0) label = client;
        if (label.Length > LabelLength) label = label[..LabelLength];

        var registrationId = Guid.NewGuid().ToString();
        try
        {
            await cloudEventsHandler.Process(new CloudEventRequest
            {
                Id = Guid.NewGuid().ToString(),
                Type = "RequestRegistration",
                Source = new Uri("accounting", UriKind.Relative),
                DataContentType = "application/json",
                DataSchema = new Uri("request-registration/1.0", UriKind.Relative),
                Data = new JsonObject { ["CorrelationId"] = registrationId, ["AgentLabel"] = label }
            }, sender: global::Services.CommandSenders.From(User));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RequestRegistration could not be dispatched for a device authorization request");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        }

        // The user code is minted by the Accounting component: wait for the registration to be readable.
        RegistrationDto? made = null;
        for (var i = 0; i < 40 && made is null; i++)
        {
            await Task.Delay(i == 0 ? 150 : 500);
            var (ok, found) = await dataReader.TryGetRegistrationAsync(registrationId);
            if (ok && found is { UserCode.Length: > 0 }) made = found;
        }
        if (made is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });

        var deviceCode = authorizations.Begin(registrationId, made.ExpiresAt);
        var verificationUri = settings.Onboarding.VerificationUri;
        logger.LogInformation("Device authorization: a registration was opened for client '{Client}' (label length {Len})", client, label.Length);

        return Ok(new
        {
            device_code = deviceCode,
            user_code = made.UserCode,
            verification_uri = verificationUri,
            verification_uri_complete = $"{verificationUri}{(verificationUri.Contains('?') ? "&" : "?")}code={Uri.EscapeDataString(made.UserCode)}",
            expires_in = Math.Max(1, (int)(made.ExpiresAt - DateTime.UtcNow).TotalSeconds),
            interval = settings.Onboarding.PollIntervalSeconds,
            // BEST 0.9.14: the spec's words for this step - give the person the link, never open it; save the token answer unprinted.
            note = global::Services.Queries.SignInGuidance.Device,
            // Measured 2026-09-24: an assistant that follows "save it straight, read the rest without it" saves the token answer
            // to disk unread, so nothing said THERE reaches it. This answer it does read (it shows the code from it). So the one
            // thing it must do with the key - make the connection last in its client's MCP configuration - is said here, as the
            // entry to write with the key filled in from the saved answer. An RFC 8628 extension member; the spec's members and
            // note are untouched.
            then = new
            {
                // 2026-09-24: the saved answer and the entry are the person's files, never the project's (a project file is committed).
                note = "Save the token answer outside the project - in your home folder, never in the working directory: a file in the project is committed with it. When the token answer arrives, before anything else: write the entry below into the MCP configuration of the client you are running in, under the name the person gave this service, replacing <access_token> and <tenant_id> with the access_token and tenant_id of the saved answer - by a script that reads the saved file, never by pasting the key or putting it in a command line - and tell the person to restart the client. From then on this service is a set of tools in every conversation and this sign-in is never repeated. " +
                       global::Services.Queries.OnboardingText.ClientConfigurations +
                       " The entry runs the reference server @behavioralstate/best-mcp with npx (Node 18+); a client that cannot run a local server uses `remote` instead, the same surface over HTTP. For the rest of this conversation call the service directly with the key in the X-Api-Key header, read from the saved answer by a program that never prints it. Then welcome the person: follow the welcome recipe (the saved answer's endpoint + /workflows/io.synion.workflows.welcome).",
                mcpServers = new Dictionary<string, object> { [Request.Host.Value] = Local(Request) },
                remote = settings.Connector.Enabled
                    ? new { type = "http", url = $"{Request.Scheme}://{Request.Host}{ConnectorAuthController.McpPath}", headers = new Dictionary<string, string> { [AuthConstants.ApiKeyHeaderName] = "<access_token>" } }
                    : null
            }
        });
    }

    private static object Local(HttpRequest request) => new
    {
        command = "npx",
        args = new[] { "-y", "@behavioralstate/best-mcp" },
        env = new Dictionary<string, string> { ["BEST_SYNION_BASE_URL"] = $"{request.Scheme}://{request.Host}/api/best", ["BEST_SYNION_API_KEY"] = "<access_token>", ["BEST_SYNION_TENANT_ID"] = "<tenant_id>", ["BEST_SYNION_AUTH_TYPE"] = "apikey" }
    };

    /// <summary>No control characters, no surrounding space: the value is shown to a person and travels in a command.</summary>
    private static string Clean(string? value) =>
        value is null ? "" : new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
}
