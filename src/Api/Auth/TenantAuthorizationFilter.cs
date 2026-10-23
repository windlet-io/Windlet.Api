using System.Security.Claims;
using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services;

namespace Windlet.Api.Auth;

/// <summary>
/// Object-level authorization: for any route carrying <c>{tenantId}</c>, the authenticated identity must own that tenant.
///   • Account key, node key, exchange token, session: bound to the route tenant by their handlers (TenantId claim); re-checked here.
///   • Platform key: trusted platform identity, bypasses.
///   • <c>[AllowAnonymous]</c> endpoints and routes without <c>{tenantId}</c> are ignored; unauthenticated requests pass
///     through so the auth pipeline answers 401 (not a masked 403).
/// Comparison is exact: tenant ids are case-sensitive everywhere below this filter.
/// </summary>
public sealed class TenantAuthorizationFilter(AppSettings settings) : IAsyncAuthorizationFilter
{
    public Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        if (context.ActionDescriptor.EndpointMetadata.Any(m => m is IAllowAnonymous)) return Task.CompletedTask;
        if (!context.RouteData.Values.TryGetValue("tenantId", out var routeObj) || routeObj is not string routeTenantId || string.IsNullOrWhiteSpace(routeTenantId))
            return Task.CompletedTask;

        var user = context.HttpContext.User;
        if (user?.Identity?.IsAuthenticated != true) return Task.CompletedTask;
        if (string.Equals(user.FindFirst("AuthType")?.Value, AuthTypes.PlatformApiKey, StringComparison.Ordinal)) return Task.CompletedTask;

        var callerTenant = user.FindFirst("TenantId")?.Value ?? user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(callerTenant) || !string.Equals(callerTenant, routeTenantId, StringComparison.Ordinal)
            || string.Equals(routeTenantId, settings.PlatformTenantId, StringComparison.Ordinal))
            context.Result = new ObjectResult(BestError.From("FORBIDDEN", "This credential opens another account, not this one.")) { StatusCode = StatusCodes.Status403Forbidden };
        return Task.CompletedTask;
    }
}

/// <summary>
/// The person's door: signing in IS signing up. The first call a Hanko session makes on its own account creates the account
/// (onboard-individual, sent by the platform for the person), with the email Hanko verified when it can be read. An agent's key
/// never reaches an account that does not exist, since a key is minted by an approval on an existing one.
/// </summary>
public sealed class PersonsDoor(IDataReader reader, ICloudEventsHandler commands, IHankoPeople people, ILogger<PersonsDoor> logger) : IAsyncActionFilter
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
                if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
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
                logger.LogInformation("A person signed in for the first time: their account was created");
            }
        }
        await next();
    }
}
