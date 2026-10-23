using System.Security.Claims;
using System.Text.Json;
using Contracts.Model;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Api.Baas.Auth;

/// <summary>
/// The admin lane (2026-10-11, Synion.Docs#93): an administrator is a PERSON, signed in to the admin site with the admin
/// Hanko project, and the BaaS authenticates that session itself — the same scheme shape as <see cref="SessionAuthentication"/>,
/// against the admin project's keys (<c>AdminJwtSettings</c>). What it opens is decided by the lane, never by a bypass: the
/// platform tenant's route only (<see cref="TenantAuthorizationFilter"/>), and on it the queries declared for the admin
/// (<see cref="Contracts.QueryLanes.Admin"/>), never the machines' lists and never a command. The platform key stays what it
/// was: the Api host's and the process managers' credential. A host without <c>AdminJwtSettings</c> has no admin lane at all.
/// </summary>
public static class AdminSessionAuthentication
{
    public const string SchemeName = "AdminSession";

    public static AuthenticationBuilder AddAdminSession(this AuthenticationBuilder builder, JwtSettings admin)
    {
        builder.AddJwtBearer(SchemeName, options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = admin.Issuer,
                ValidateAudience = true,
                // One project may answer for more than one admin site (admin.dotquant.io, admin.synion.io): the settings list them.
                ValidAudiences = admin.Audience.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true
            };
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    if (string.IsNullOrWhiteSpace(admin.Issuer) || !context.Request.Headers.Authorization.ToString().StartsWith("Bearer eyJ", StringComparison.Ordinal))
                        context.NoResult();
                    return Task.CompletedTask;
                },
                OnTokenValidated = context =>
                {
                    var subject = context.Principal?.FindFirst("sub")?.Value;
                    if (string.IsNullOrWhiteSpace(subject) || context.Principal!.Identity is not ClaimsIdentity identity)
                    {
                        context.Fail("The session names no one.");
                        return Task.CompletedTask;
                    }
                    // No TenantId: an admin owns no account. The lane is the claim the filters and the controller read.
                    identity.AddClaims([new Claim(ClaimTypes.Name, subject), new Claim("AuthType", SchemeName), new Claim("AdminId", subject)]);
                    if (Email(context.Principal) is { } email)
                        identity.AddClaim(new Claim("AdminEmail", email));
                    return Task.CompletedTask;
                },
                OnAuthenticationFailed = context =>
                {
                    // Every listed scheme is tried on every request, so a PERSON's session reaches this one too and fails on the
                    // issuer: that is the tenant lane at work, not a refusal. A token FROM the admin project that fails (audience,
                    // key, lifetime) is the one worth a warning: its reason is operational, not secret.
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<AdminHankoKeys>>();
                    if (context.Exception is SecurityTokenInvalidIssuerException)
                        logger.LogDebug("A session from another issuer was not an admin session");
                    else
                        logger.LogWarning("An admin session was refused: {Reason}", context.Exception.Message);
                    return Task.CompletedTask;
                }
            };
        });
        builder.Services.AddSingleton<IAdminHankoKeys>(sp => new AdminHankoKeys(new HankoKeys(admin, sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<ILogger<HankoKeys>>())));
        builder.Services.AddHostedService(sp => new AdminHankoKeysAtStart(sp.GetRequiredService<IAdminHankoKeys>(), admin));
        builder.Services.AddOptions<JwtBearerOptions>(SchemeName).Configure<IAdminHankoKeys>((options, keys) =>
            options.TokenValidationParameters.IssuerSigningKeyResolver = (_, _, kid, _) => keys.Get(kid));
        return builder;
    }

    /// <summary>Hanko writes the email as an object (address, is_primary, is_verified); a plain string is taken as it is.</summary>
    private static string? Email(ClaimsPrincipal principal)
    {
        var raw = principal.FindFirst("email")?.Value;
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!raw.TrimStart().StartsWith('{')) return raw;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("address", out var address) && address.ValueKind == JsonValueKind.String ? address.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The keys the ADMIN Hanko project signs sessions with — a set of its own, beside the tenant project's.</summary>
public interface IAdminHankoKeys
{
    IEnumerable<SecurityKey> Get(string? keyId);
    void Refresh();
}

public sealed class AdminHankoKeys(HankoKeys keys) : IAdminHankoKeys
{
    public IEnumerable<SecurityKey> Get(string? keyId) => keys.Get(keyId);
    public void Refresh() => keys.Refresh();
}

/// <summary>Starts the first read of the admin project's keys as the host starts; a host without the settings reads nothing.</summary>
public sealed class AdminHankoKeysAtStart(IAdminHankoKeys keys, JwtSettings admin) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(admin.JwksEndpoint)) keys.Refresh();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
