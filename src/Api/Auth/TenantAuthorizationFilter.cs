using System.Security.Claims;
using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Api.Auth;

/// <summary>
/// Object-level authorization: for any route carrying <c>{tenantId}</c>, the authenticated identity must own that tenant.
///   • Account key, node key, exchange token, session: bound to the route tenant by their handlers (TenantId claim); re-checked here.
///   • A person's key, session or exchange token on a workspace they are in (the Member document, read at every call): let in as
///     that person, the workspace and their role granted on this request.
///   • The admin feed's id (<see cref="AdminFeed.Tenant"/>) is no account's: every credential is refused on a route that names it.
///   • Platform key: trusted platform identity, bypasses.
///   • Admin session or admin key (Windlet.Ui#29): the admin route only, the platform tenant's; on an account's route it is refused,
///     and nothing but these and the platform key opens the admin route.
///   • <c>[AllowAnonymous]</c> endpoints and routes without <c>{tenantId}</c> are ignored; unauthenticated requests pass
///     through so the auth pipeline answers 401 (not a masked 403).
/// Comparison is exact: tenant ids are case-sensitive everywhere below this filter.
/// </summary>
public sealed class TenantAuthorizationFilter(AppSettings settings, IDataReader reader) : IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        if (context.ActionDescriptor.EndpointMetadata.Any(m => m is IAllowAnonymous)) return;
        if (!context.RouteData.Values.TryGetValue("tenantId", out var routeObj) || routeObj is not string routeTenantId || string.IsNullOrWhiteSpace(routeTenantId))
            return;

        var user = context.HttpContext.User;
        if (user?.Identity?.IsAuthenticated != true) return;
        if (AdminFeed.Is(routeTenantId))
        {
            context.Result = new ObjectResult(BestError.From("FORBIDDEN",
                $"{AdminFeed.Tenant} is the platform's own feed and no account's: an administrator reads it on the admin lane's events, at /api/best/tenants/{settings.PlatformTenantId}/events/stream.")) { StatusCode = StatusCodes.Status403Forbidden };
            return;
        }
        if (string.Equals(user.FindFirst("AuthType")?.Value, AuthTypes.PlatformApiKey, StringComparison.Ordinal)) return;
        if (AdminLane.IsAdmin(user))
        {
            if (!string.Equals(routeTenantId, settings.PlatformTenantId, StringComparison.Ordinal))
                context.Result = new ObjectResult(BestError.From("FORBIDDEN",
                    $"An administrator's credential opens the admin lane only, at /api/best/tenants/{settings.PlatformTenantId}; an account's surface is opened by that account's key or its person's session.")) { StatusCode = StatusCodes.Status403Forbidden };
            return;
        }

        if (string.Equals(routeTenantId, settings.PlatformTenantId, StringComparison.Ordinal))
        {
            context.Result = new ObjectResult(BestError.From("FORBIDDEN",
                "This route is the administrators' lane: it opens to an administrator's own session or their agent's admin key, never to an account's credential.")) { StatusCode = StatusCodes.Status403Forbidden };
            return;
        }
        var callerTenant = user.FindFirst("TenantId")?.Value ?? user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        if (string.Equals(callerTenant, routeTenantId, StringComparison.Ordinal) || WorkspaceAccess.Granted(user, routeTenantId)) return;
        if (!string.IsNullOrWhiteSpace(callerTenant) && user.FindFirst("AuthType")?.Value is AuthTypes.Session or AuthTypes.BestToken)
        {
            var (read, role) = await WorkspaceAccess.RoleAsync(reader, callerTenant, routeTenantId);
            if (!read)
            {
                context.Result = new ObjectResult(BestError.From("UNAVAILABLE", "The workspace's people could not be read; try again in a moment.")) { StatusCode = StatusCodes.Status503ServiceUnavailable };
                return;
            }
            if (role is not null)
            {
                var (workspaceRead, workspace) = await reader.TryGetAccountAsync(routeTenantId);
                if (!workspaceRead)
                {
                    context.Result = new ObjectResult(BestError.From("UNAVAILABLE", "The workspace could not be read; try again in a moment.")) { StatusCode = StatusCodes.Status503ServiceUnavailable };
                    return;
                }
                if (DirectorySession.Missing(workspace, user) is { } provider)
                {
                    context.Result = new ObjectResult(BestError.From("FORBIDDEN", DirectorySession.Refusal(provider), new { sign_in_with = provider })) { StatusCode = StatusCodes.Status403Forbidden };
                    return;
                }
                WorkspaceAccess.Grant(user, routeTenantId, role);
                return;
            }
        }
        context.Result = new ObjectResult(BestError.From("FORBIDDEN", "This credential opens another account, not this one.")) { StatusCode = StatusCodes.Status403Forbidden };
    }
}

/// <summary>
/// The person's door: signing in IS signing up. The first call a Hanko session makes on its own account creates the account
/// (onboard-individual, sent by the platform for the person to Windlet.Accounting), with the email Hanko verified when it can
/// be read, and the call goes on once the account is in the store. An agent's key
/// never reaches an account that does not exist, since a key is minted by an approval on an existing one.
/// </summary>
public sealed class PersonsDoor(IDataReader reader, ICloudEventsHandler commands, IHankoPeople people, AppSettings settings, ILogger<PersonsDoor> logger) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var user = context.HttpContext.User;
        if (string.Equals(user.FindFirst("AuthType")?.Value, AuthTypes.Session, StringComparison.Ordinal)
            && user.FindFirst("TenantId")?.Value is { Length: > 0 } person
            && context.RouteData.Values.TryGetValue("tenantId", out var route) && route is string tenant && string.Equals(tenant, person, StringComparison.Ordinal))
        {
            var (read, account) = await reader.TryGetAccountAsync(person);
            if (read && account is null)
            {
                string? email = null;
                var authorization = context.HttpContext.Request.Headers.Authorization.ToString();
                if (!DirectorySession.Is(user) && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    (_, email) = await people.PrimaryEmailAsync(authorization["Bearer ".Length..].Trim(), context.HttpContext.RequestAborted);
                var data = new JsonObject { ["UserId"] = person };
                if (email is { Length: > 0 }) data["Email"] = email;
                await commands.Process(new CloudEventRequest
                {
                    Id = Guid.NewGuid().ToString(),
                    Type = "OnboardIndividual",
                    Source = new Uri("platform", UriKind.Relative),
                    DataContentType = "application/json",
                    DataSchema = new Uri("onboard-individual/1.0", UriKind.Relative),
                    Data = data
                }, sender: new CommandSender(person, CommandSender.Person));
                // Accounting opens it a moment later: the call goes on once the account is in the store, within the settle bound.
                if (!await Settle.UntilAsync(async () => (await reader.TryGetAccountAsync(person)) is (true, not null),
                        TimeSpan.FromSeconds(Math.Max(1, settings.SettleSeconds)), context.HttpContext.RequestAborted))
                {
                    logger.LogError("A person's first sign-in: the account did not reach the store within {Seconds}s", settings.SettleSeconds);
                    context.Result = new ObjectResult(BestError.From("UNAVAILABLE", "Your account is being opened; try again in a moment.")) { StatusCode = StatusCodes.Status503ServiceUnavailable };
                    return;
                }
                logger.LogInformation("A person signed in for the first time: their account was created");
            }
        }
        await next();
    }
}
