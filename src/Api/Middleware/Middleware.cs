using Contracts.Model;
using Services;

namespace Api.Middleware;

public class ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception for {Method} {Path}", context.Request.Method, context.Request.Path);
            if (context.Response.HasStarted)
            {
                context.Abort();
                return;
            }
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response.WriteAsJsonAsync(new { error = "An unexpected error occurred." });
        }
    }
}

/// <summary>
/// The guest surface's throttle on refused tokens (Synion.Docs#4), the BaaS's AuthFailThrottleMiddleware for this host: an
/// address whose guest reads were refused (401) AuthFailPermitLimit times in a row within the window gets 429 on the guest
/// surface until the window ends. Only /api/synion/shared counts and is blocked: an owner whose session lapsed on the same
/// address keeps their own pages. Counted in this host's memory (<see cref="AuthFailLedger"/>), as the guest-read limits are.
/// </summary>
public class GuestAuthFailThrottleMiddleware(RequestDelegate next, ILogger<GuestAuthFailThrottleMiddleware> logger, AppSettings settings)
{
    private readonly AuthFailLedger _ledger = new(settings.RateLimit.AuthFailPermitLimit, TimeSpan.FromSeconds(settings.RateLimit.AuthFailWindowSeconds));

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/api/synion/shared"))
        {
            await next(context);
            return;
        }

        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (_ledger.BlockedFor(ip, DateTime.UtcNow) is { } wait)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.Response.Headers.RetryAfter = ((int)wait.TotalSeconds + 1).ToString();
            return;
        }

        await next(context);

        if (_ledger.Record(ip, context.Response.StatusCode == StatusCodes.Status401Unauthorized, DateTime.UtcNow))
            logger.LogInformation("Guest reads from {IP} blocked for {Seconds}s after {Count} refused tokens", ip, settings.RateLimit.AuthFailWindowSeconds, settings.RateLimit.AuthFailPermitLimit);
    }
}

/// <summary>Request-line logging for every call except the health probe; non-success responses carry their body.</summary>
public class RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.Equals("/healthz", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        var path = Logged(context.Request.Path);
        logger.LogInformation("{Method} {Path}{Query} from {RemoteIp}", context.Request.Method, path, context.Request.QueryString, context.Connection.RemoteIpAddress);

        // The assistant's event stream passes straight through: a captured response says nothing until it ends, so the page
        // would hear a turn only once it was over, and the ingress gives up on one that outlasts its read timeout. A turn
        // refused before it streams still logs its status; what went wrong inside one, the assistant logs itself.
        if (Controllers.AssistantController.IsTurn(context.Request.Path))
        {
            await next(context);
            if (context.Response.StatusCode >= 400)
                logger.Log(context.Response.StatusCode >= 500 ? LogLevel.Error : LogLevel.Information, "Response {Status} for {Method} {Path} (an event stream: its body is not kept)",
                    context.Response.StatusCode, context.Request.Method, path);
            return;
        }

        var originalBody = context.Response.Body;
        try
        {
            using var buffer = new MemoryStream();
            context.Response.Body = buffer;
            await next(context);

            if (context.Response.StatusCode >= 400)
            {
                buffer.Seek(0, SeekOrigin.Begin);
                var text = await new StreamReader(buffer).ReadToEndAsync();
                buffer.Seek(0, SeekOrigin.Begin);
                if (context.Response.StatusCode >= 500)
                    logger.LogError("Response {Status} for {Method} {Path}: {Body}", context.Response.StatusCode, context.Request.Method, path, text);
                else
                    logger.LogInformation("Response {Status} for {Method} {Path}: {Body}", context.Response.StatusCode, context.Request.Method, path, text);
            }

            buffer.Seek(0, SeekOrigin.Begin);
            await buffer.CopyToAsync(originalBody);
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    /// <summary>The path as logged: an activation code (…/registrations/{code}) never reaches the log (Synion.Docs#23).</summary>
    public static string Logged(PathString path)
    {
        const string marker = "/registrations/";
        var p = path.Value ?? string.Empty;
        var at = p.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? p : p[..(at + marker.Length)] + "…";
    }
}
