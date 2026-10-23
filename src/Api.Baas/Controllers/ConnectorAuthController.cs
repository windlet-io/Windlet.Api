using Api.Baas.Auth;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Api.Baas.Controllers;

/// <summary>
/// The sign-in a connector needs (2026-09-20): the MCP authorization profile of OAuth 2.1 — discovery documents, dynamic
/// client registration, authorization code with PKCE — in front of the hosted MCP endpoint (<see cref="McpController"/>).
///
/// Nothing here is a second way to be approved. <c>authorize</c> makes the SAME registration an agent makes with
/// request-registration and sends the browser to the SAME activation page; the person signs in, sees who is asking and
/// where the key will go, and approves; <c>continue</c> brings the browser back with a code; the token endpoint
/// (<see cref="BestAuthController"/>) redeems it for the account's one key. What the device flow does by polling, this
/// does by redirect, because a connector has a browser and no patience.
///
/// Every route answers 404 while <see cref="ConnectorSettings.Upstream"/> is empty: the lane is off, and unadvertised.
/// </summary>
[AllowAnonymous]
[ApiController]
public class ConnectorAuthController(
    IDataReader dataReader,
    ICloudEventsHandler cloudEventsHandler,
    ConnectorAuthorizations authorizations,
    AppSettings settings,
    ILogger<ConnectorAuthController> logger) : ControllerBase
{
    public const string McpPath = "/mcp";
    public const string AuthorizePath = "/api/best/auth/authorize";
    public const string ContinuePath = "/api/best/auth/continue";
    public const string RegisterPath = "/api/best/auth/register";
    public const string ProtectedResourcePath = "/.well-known/oauth-protected-resource";
    public const string AuthorizationServerPath = "/.well-known/oauth-authorization-server";
    /// <summary>One scope: the account, as its key gives it. A connector is the person's assistant, not a narrower party.</summary>
    public const string Scope = "synion";

    private string Origin => $"{Request.Scheme}://{Request.Host}";
    private string Secret => settings.BestAuth.TokenSigningSecret;
    private bool Off => !settings.Connector.Enabled || string.IsNullOrWhiteSpace(Secret);

    // ── discovery (RFC 9728, RFC 8414) ────────────────────────────────────────

    /// <summary>Clients ask for the resource's own document first (the path-suffixed form), then the origin's.</summary>
    [HttpGet("~" + ProtectedResourcePath)]
    [HttpGet("~" + ProtectedResourcePath + McpPath)]
    public IActionResult ProtectedResource() => Off ? NotFound() : Ok(new
    {
        resource = Origin + McpPath,
        authorization_servers = new[] { Origin },
        scopes_supported = new[] { Scope },
        bearer_methods_supported = new[] { "header" },
        resource_name = "Sudio"
    });

    [HttpGet("~" + AuthorizationServerPath)]
    [HttpGet("~" + AuthorizationServerPath + McpPath)]
    public IActionResult AuthorizationServer() => Off ? NotFound() : Ok(new
    {
        issuer = Origin,
        authorization_endpoint = Origin + AuthorizePath,
        token_endpoint = Origin + BestAuthController.TokenPath,
        registration_endpoint = Origin + RegisterPath,
        response_types_supported = new[] { "code" },
        grant_types_supported = new[] { "authorization_code" },
        code_challenge_methods_supported = new[] { "S256" },
        token_endpoint_auth_methods_supported = new[] { "none" },
        scopes_supported = new[] { Scope }
    });

    // ── dynamic client registration (RFC 7591) ────────────────────────────────

    public sealed class ClientRegistration
    {
        [JsonPropertyName("client_name")] public string? ClientName { get; set; }
        [JsonPropertyName("redirect_uris")] public List<string>? RedirectUris { get; set; }
    }

    [HttpPost("~" + RegisterPath)]
    [EnableRateLimiting("public-write")]
    public IActionResult Register([FromBody] ClientRegistration? registration)
    {
        if (Off) return NotFound();
        Response.Headers.CacheControl = "no-store";
        var uris = registration?.RedirectUris?.Distinct(StringComparer.Ordinal).ToList() ?? [];
        if (uris.Count is 0 or > ConnectorClient.MaxRedirectUris || uris.Any(u => !ConnectorClient.IsAcceptableRedirect(u)))
            return BadRequest(new { error = "invalid_redirect_uri", error_description = $"1 to {ConnectorClient.MaxRedirectUris} redirect_uris: https, http on the loopback, or an app's own scheme; no fragment." });
        var name = ConnectorClient.CleanName(registration!.ClientName);
        return StatusCode(StatusCodes.Status201Created, new
        {
            client_id = ConnectorClient.Issue(name, uris, Secret),
            client_name = name,
            redirect_uris = uris,
            grant_types = new[] { "authorization_code" },
            response_types = new[] { "code" },
            token_endpoint_auth_method = "none"
        });
    }

    // ── authorize: the registration, then the activation page ────────────────

    [HttpGet("~" + AuthorizePath)]
    [EnableRateLimiting("public-write")]
    public async Task<IActionResult> Authorize(
        [FromQuery(Name = "response_type")] string? responseType,
        [FromQuery(Name = "client_id")] string? clientId,
        [FromQuery(Name = "redirect_uri")] string? redirectUri,
        [FromQuery(Name = "state")] string? state,
        [FromQuery(Name = "code_challenge")] string? codeChallenge,
        [FromQuery(Name = "code_challenge_method")] string? codeChallengeMethod)
    {
        if (Off) return NotFound();
        Response.Headers.CacheControl = "no-store";

        // Until the client and its redirect are known to be the registered ones, nothing is redirected anywhere (RFC 6749 §4.1.2.1).
        if (!ConnectorClient.TryRead(clientId, Secret, out var clientName, out var registered) || !ConnectorClient.Matches(registered, redirectUri))
            return Plain("This sign-in request names a client or a return address Sudio does not know. Remove the connector in your assistant and add it again.");
        if (state is { Length: > 1024 }) return Back(redirectUri!, null, "invalid_request", "state is too long");
        if (responseType != "code") return Back(redirectUri!, state, "unsupported_response_type", null);
        if (codeChallengeMethod != "S256" || !Pkce.IsChallenge(codeChallenge)) return Back(redirectUri!, state, "invalid_request", "PKCE with S256 is required");

        // WHERE THE KEY GOES is part of who is asking: a client names itself, but it cannot choose the host its redirect lands on.
        var target = new Uri(redirectUri!);
        var where = target.Scheme == "https" ? target.Host : target.IsLoopback ? "this computer" : $"the {target.Scheme} app";
        var label = $"{clientName} (connector, returns to {where})";
        if (label.Length > 80) label = label[..80];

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
            logger.LogError(ex, "RequestRegistration could not be dispatched for a connector sign-in");
            return Back(redirectUri!, state, "temporarily_unavailable", null);
        }

        // The user code is minted by the Accounting component: wait for the registration to be readable.
        RegistrationDto? made = null;
        for (var i = 0; i < 40 && made is null; i++)
        {
            await Task.Delay(500);
            var (ok, found) = await dataReader.TryGetRegistrationAsync(registrationId);
            if (ok && found is { UserCode.Length: > 0 }) made = found;
        }
        if (made is null) return Back(redirectUri!, state, "temporarily_unavailable", null);

        var handle = authorizations.Begin(new ConnectorAuthorization(registrationId, clientId!, redirectUri!, state, codeChallenge!, made.ExpiresAt, Origin));
        return Redirect(QueryHelpers.AddQueryString(settings.Onboarding.VerificationUri, new Dictionary<string, string?> { ["code"] = made.UserCode, ["continue"] = handle }));
    }

    // ── continue: the person decided; back to the connector ──────────────────

    /// <summary>
    /// Where the activation page sends the browser once the person has approved or denied. The handle names the
    /// authorization; the decision is read from the registration itself, never from the URL.
    /// </summary>
    [HttpGet("~" + ContinuePath)]
    [EnableRateLimiting("public-read")]
    public async Task<IActionResult> Continue([FromQuery(Name = "request")] string? handle)
    {
        if (Off) return NotFound();
        Response.Headers.CacheControl = "no-store";
        var authorization = authorizations.Pending(handle);
        if (authorization is null)
            return Plain("This sign-in request is no longer open (they last 15 minutes, and each is used once). Go back to your assistant and connect again.");

        // The approval was accepted a moment ago; its projection lands a beat later.
        var status = RegistrationStatus.Pending;
        for (var i = 0; i < 30 && status == RegistrationStatus.Pending; i++)
        {
            if (i > 0) await Task.Delay(500);
            var (ok, registration) = await dataReader.TryGetRegistrationAsync(authorization.RegistrationId);
            if (ok && registration is not null) status = registration.EffectiveStatus(DateTime.UtcNow);
        }
        if (status == RegistrationStatus.Pending)
            return Plain("This request has not been approved yet. Go back to the page that asked you, decide, and you will be brought back here.");

        var code = authorizations.Complete(handle!, status == RegistrationStatus.Approved, TimeSpan.FromSeconds(Math.Max(30, settings.Connector.CodeTtlSeconds)));
        // The issuer is the one authorize was asked on, not this request's host: the activation page may have sent the
        // browser back through the site's other name.
        return code is null
            ? Back(authorization.RedirectUri, authorization.State, "access_denied", null, authorization.Issuer)
            : Redirect(QueryHelpers.AddQueryString(authorization.RedirectUri, Answer(authorization.State, ("code", code), ("iss", authorization.Issuer))));
    }

    private IActionResult Back(string redirectUri, string? state, string error, string? description, string? issuer = null) =>
        Redirect(QueryHelpers.AddQueryString(redirectUri, Answer(state, ("error", error), ("error_description", description), ("iss", issuer ?? Origin))));

    private static Dictionary<string, string?> Answer(string? state, params (string Key, string? Value)[] pairs)
    {
        var query = pairs.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value);
        if (state is not null) query["state"] = state;
        return query;
    }

    /// <summary>A person is looking at this, not a program: plain words, no envelope.</summary>
    private ContentResult Plain(string message) => new() { StatusCode = StatusCodes.Status400BadRequest, ContentType = "text/plain; charset=utf-8", Content = message };
}
