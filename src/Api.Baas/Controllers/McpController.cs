using Api.Baas.Auth;
using Contracts;
using Contracts.Model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Api.Baas.Controllers;

/// <summary>
/// The hosted MCP endpoint, https://synion.io/mcp (2026-09-20): what a person pastes into their assistant's connector
/// settings instead of installing Node and editing a JSON file. Behind it runs the generic best-mcp, unchanged and not
/// reachable from outside; this is the door. It takes the account's own key (X-Api-Key, as the token answer hands it
/// out) or checks the connector's Bearer — the account and its one key
/// (<see cref="ConnectorAccessToken"/>) — and hands the call on with the two headers best-mcp takes per request
/// (X-Api-Key, X-Tenant-Id), so no caller ever runs as anyone else and the process keeps no credential of its own.
///
/// No Bearer, or one whose key was replaced or revoked: 401 with the pointer a connector follows to sign in
/// (RFC 9728 §5.1). That is also how a connector learns its key is gone — it signs in again, by itself.
/// </summary>
[AllowAnonymous]
[ApiController]
public class McpController(IDataReader dataReader, IHttpClientFactory httpClientFactory, AppSettings settings, ILogger<McpController> logger) : ControllerBase
{
    /// <summary>Set on a 401 that is the first step of a sign-in, not a failed one: the consecutive-failure throttle leaves it uncounted.</summary>
    public const string ChallengeItem = "connector-challenge";

    [HttpPost("~" + ConnectorAuthController.McpPath)]
    public async Task<IActionResult> Call(CancellationToken cancel)
    {
        if (!settings.Connector.Enabled) return NotFound();

        string tenantId, apiKey;
        var presentedKey = Request.Headers[AuthConstants.ApiKeyHeaderName].ToString();
        if (!string.IsNullOrWhiteSpace(presentedKey))
        {
            // The account's own key, as the token answer hands it out (the credential block's mcp entry is this server with
            // the key in this header): no second sign-in for MCP. The tenant is the key's, found by its hash — never one the
            // caller names. An assistant that read the manifest's oauth2 binding as "MCP needs another flow" stayed on HTTP.
            var (found, tenant) = await dataReader.TryFindTenantByApiKeyHashAsync(AuthConstants.Sha256Hex(presentedKey));
            if (!found) return StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (tenant is null) return AskToSignIn("invalid_token");
            (tenantId, apiKey) = (tenant, presentedKey);
        }
        else
        {
            var header = Request.Headers.Authorization.ToString();
            var bearer = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
            if (bearer is null)
            {
                HttpContext.Items[ChallengeItem] = true;
                return AskToSignIn(null);
            }
            if (!ConnectorAccessToken.TryParse(bearer, out tenantId, out apiKey) || !await dataReader.TryValidateApiKeyAsync(tenantId, AuthConstants.Sha256Hex(apiKey)))
                return AskToSignIn("invalid_token");
        }

        using var forward = new HttpRequestMessage(HttpMethod.Post, settings.Connector.Upstream) { Content = new StreamContent(Request.Body) };
        forward.Content.Headers.TryAddWithoutValidation("Content-Type", Request.ContentType ?? "application/json");
        forward.Headers.TryAddWithoutValidation("Accept", Request.Headers.Accept.ToString() is { Length: > 0 } accept ? accept : "application/json, text/event-stream");
        foreach (var name in new[] { "Mcp-Session-Id", "Mcp-Protocol-Version", "Last-Event-ID" })
            if (Request.Headers.TryGetValue(name, out var value)) forward.Headers.TryAddWithoutValidation(name, value.ToString());
        forward.Headers.TryAddWithoutValidation(AuthConstants.ApiKeyHeaderName, apiKey);
        forward.Headers.TryAddWithoutValidation("X-Tenant-Id", tenantId);

        HttpResponseMessage upstream;
        try
        {
            upstream = await httpClientFactory.CreateClient("mcp").SendAsync(forward, HttpCompletionOption.ResponseHeadersRead, cancel);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogError(ex, "The MCP upstream did not answer");
            return StatusCode(StatusCodes.Status502BadGateway);
        }

        using (upstream)
        {
            Response.StatusCode = (int)upstream.StatusCode;
            if (upstream.Content.Headers.ContentType is { } type) Response.ContentType = type.ToString();
            foreach (var name in new[] { "Mcp-Session-Id" })
                if (upstream.Headers.TryGetValues(name, out var values)) Response.Headers[name] = values.ToArray();
            Response.Headers.CacheControl = "no-store";
            // An answer may be an event stream: nothing between the upstream and the connector holds it back.
            HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
            await upstream.Content.CopyToAsync(Response.Body, cancel);
        }
        return new EmptyResult();
    }

    /// <summary>best-mcp is stateless over HTTP: there is no stream to open and no session to end (the MCP transport allows 405 here).</summary>
    [HttpGet("~" + ConnectorAuthController.McpPath)]
    [HttpDelete("~" + ConnectorAuthController.McpPath)]
    public IActionResult NoStream()
    {
        if (!settings.Connector.Enabled) return NotFound();
        Response.Headers.Allow = "POST";
        return StatusCode(StatusCodes.Status405MethodNotAllowed);
    }

    private IActionResult AskToSignIn(string? error)
    {
        var metadata = $"{Request.Scheme}://{Request.Host}{ConnectorAuthController.ProtectedResourcePath}";
        Response.Headers.WWWAuthenticate = error is null
            ? $"Bearer resource_metadata=\"{metadata}\""
            : $"Bearer error=\"{error}\", resource_metadata=\"{metadata}\"";
        return Unauthorized();
    }
}
