using System.Net.Http.Headers;
using System.Text;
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
/// The registry's token endpoint (Windlet.Ui#44), the realm <c>registry.windlet.io</c> sends a client to: Docker token
/// authentication, asked with the account's id and key as Basic credentials (<c>docker login</c>, GET) or as an OAuth2 password
/// grant (containerd, POST). It answers a short-lived token granting pull and push on the repositories under the account's own
/// id, and nothing else asked; a workspace's id with the key of a person in it opens the workspace's namespace, as long as they are. An administrator pushing a stack (Windlet.Ui#53) logs in with the platform tenant's id and their
/// agent's admin key, and is granted the platform's namespaces alone, the stacks and the Playground's images. Every response is no-store; the credentials are never logged.
/// </summary>
[AllowAnonymous]
[ApiController]
public class RegistryTokenController(IDataReader dataReader, RegistryTokens tokens, KeyUses keyUses, AppSettings settings, ILogger<RegistryTokenController> logger) : ControllerBase
{
    public const string TokenPath = "/api/best/auth/registry-token";

    [HttpGet("~" + TokenPath)]
    public Task<IActionResult> Basic([FromQuery] string? service, [FromQuery(Name = "scope")] string[]? scope)
    {
        NoStore();
        string? user = null, password = null;
        if (AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out var header)
            && string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase) && header.Parameter is { } encoded)
        {
            try
            {
                var pair = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                var colon = pair.IndexOf(':');
                if (colon > 0) (user, password) = (pair[..colon], pair[(colon + 1)..]);
            }
            catch (FormatException) { }
        }
        return IssueAsync(service, scope ?? [], user, password);
    }

    [HttpPost("~" + TokenPath)]
    [Consumes("application/x-www-form-urlencoded")]
    public Task<IActionResult> Password(
        [FromForm(Name = "grant_type")] string? grantType,
        [FromForm(Name = "service")] string? service,
        [FromForm(Name = "scope")] string? scope,
        [FromForm(Name = "username")] string? username,
        [FromForm(Name = "password")] string? password)
    {
        NoStore();
        return grantType == "password"
            ? IssueAsync(service, [scope], username, password)
            : Task.FromResult<IActionResult>(BadRequest(new { error = "unsupported_grant_type", error_description = "grant_type must be password, with username = the account id and password = its key." }));
    }

    private void NoStore()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
    }

    private async Task<IActionResult> IssueAsync(string? service, IEnumerable<string?> scopes, string? tenantId, string? key)
    {
        if (!tokens.Enabled) return NotFound();
        if (service is not null && service != settings.Registry.Host)
            return BadRequest(new { error = "invalid_request", error_description = $"service must be {settings.Registry.Host}." });
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(key))
            return Refused();
        if (string.Equals(tenantId, settings.PlatformTenantId, StringComparison.Ordinal))
            return await IssueToAdministratorAsync(scopes, key);
        bool valid;
        try
        {
            var hash = AuthConstants.Sha256Hex(key);
            valid = await dataReader.TryValidateApiKeyAsync(tenantId, hash);
            if (valid) _ = keyUses.Note(tenantId, hash);
            else
            {
                var (read, person, role) = await WorkspaceAccess.KeyInWorkspaceAsync(dataReader, tenantId, hash);
                if (!read) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
                valid = role is not null;
                if (valid && person is not null) _ = keyUses.Note(person, hash);
            }
        }
        catch (PlatformUnavailableException) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" }); }
        if (!valid) return Refused();
        var access = RegistryTokens.Grant(tenantId, scopes);
        var (token, expiresIn, issuedAt) = tokens.Issue(tenantId, access, DateTimeOffset.UtcNow);
        logger.LogInformation("Registry token: issued for {Count} repositories, {Seconds}s", access.Count, expiresIn);
        return Ok(new { token, access_token = token, expires_in = expiresIn, issued_at = issuedAt.ToString("O") });
    }

    private async Task<IActionResult> IssueToAdministratorAsync(IEnumerable<string?> scopes, string key)
    {
        if (!settings.HasAdministrators) return Refused();
        (bool Read, Administrator? Administrator) found;
        try { found = await dataReader.TryFindAdministratorByKeyHashAsync(AuthConstants.Sha256Hex(key)); }
        catch (PlatformUnavailableException) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" }); }
        if (!found.Read) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "temporarily_unavailable" });
        if (found.Administrator is not { } administrator) return Refused();
        var access = RegistryTokens.GrantPlatform(scopes);
        var (token, expiresIn, issuedAt) = tokens.Issue($"admin:{administrator.Id}", access, DateTimeOffset.UtcNow);
        logger.LogInformation("Registry token: issued to an administrator for {Count} platform repositories, {Seconds}s", access.Count, expiresIn);
        return Ok(new { token, access_token = token, expires_in = expiresIn, issued_at = issuedAt.ToString("O") });
    }

    private IActionResult Refused()
    {
        Response.Headers.WWWAuthenticate = $"Basic realm=\"{settings.Registry.Host}\"";
        return Unauthorized(new { error = "invalid_client", error_description = $"The username is the account id and the password its key (the one your connection holds). An administrator pushing a stack logs in as {settings.PlatformTenantId} with their admin key." });
    }
}
