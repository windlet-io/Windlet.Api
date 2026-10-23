using System.Security.Claims;
using Contracts.Model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Api.Baas.Auth;

/// <summary>
/// Object-level authorization for the BaaS surface. For any route carrying a <c>{tenantId}</c>
/// segment, the authenticated identity must own that tenant.
///   • Tenant API key / exchange token: bound to the route tenant by their handlers (TenantId claim) — defence in depth here.
///   • Platform key (<c>AuthType=PlatformApiKey</c>): trusted platform identity — bypasses.
///   • Admin session (<c>AuthType=AdminSession</c>, Synion.Docs#93): the platform tenant's route only — an administrator
///     owns no account, and the lane is a grant, never a bypass; any other tenant's route is forbidden.
///   • A SHARED WORKSPACE (2026-10-14, Synion.Docs#94): a person's session, or their agent's key, opens a workspace they are a
///     MEMBER of — the Member document in the workspace's partition, read at every request, so a removal shuts the door at the
///     next call. The identity stays the person's; the request is granted the workspace and the role (WorkspaceAccess).
///   • <c>[AllowAnonymous]</c> endpoints and routes without <c>{tenantId}</c> are ignored; unauthenticated
///     requests pass through so the auth pipeline answers 401 (not a masked 403).
/// Comparison is exact — tenant ids are case-sensitive everywhere below this filter (index names).
/// </summary>
public sealed class TenantAuthorizationFilter(AppSettings settings, Contracts.IDataReader dataReader) : IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        if (context.ActionDescriptor.EndpointMetadata.Any(m => m is IAllowAnonymous))
            return;

        if (!context.RouteData.Values.TryGetValue("tenantId", out var routeObj)
            || routeObj is not string routeTenantId
            || string.IsNullOrWhiteSpace(routeTenantId))
            return;

        var user = context.HttpContext.User;
        if (user?.Identity?.IsAuthenticated != true)
            return;

        if (string.Equals(user.FindFirst("AuthType")?.Value, "PlatformApiKey", StringComparison.Ordinal))
            return;
        var lane = user.FindFirst("AuthType")?.Value;
        if (string.Equals(lane, AdminSessionAuthentication.SchemeName, StringComparison.Ordinal) || string.Equals(lane, AdminKeyAuthenticationHandler.SchemeName, StringComparison.Ordinal))
        {
            if (!string.Equals(routeTenantId, settings.PlatformTenantId, StringComparison.Ordinal))
                context.Result = new ForbidResult();
            return;
        }

        var callerTenant = user.FindFirst("TenantId")?.Value
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(callerTenant))
        {
            context.Result = new ForbidResult();
            return;
        }
        if (string.Equals(callerTenant, routeTenantId, StringComparison.Ordinal))
            return;

        // A shared workspace: only a person's own credential (their session, their agent's key), never a read-only token or a guest's.
        if (lane is not ("Session" or "ApiKey") || string.Equals(routeTenantId, settings.PlatformTenantId, StringComparison.Ordinal))
        {
            context.Result = new ForbidResult();
            return;
        }
        if (global::Services.WorkspaceAccess.Standing(user, routeTenantId) is not null)
            return; // the key handler already found the Member document
        var (read, role) = await global::Services.WorkspaceAccess.RoleAsync(dataReader, callerTenant, routeTenantId);
        if (!read)
        {
            context.Result = new ObjectResult(Contracts.BestError.From("SERVICE_UNAVAILABLE", "The workspace's members could not be read; try again.")) { StatusCode = StatusCodes.Status503ServiceUnavailable };
            return;
        }
        if (role is null)
        {
            context.Result = new ForbidResult();
            return;
        }
        global::Services.WorkspaceAccess.Grant(user, routeTenantId, role);
    }
}
