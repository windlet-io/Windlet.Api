using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Windlet.Contracts;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Api.Filters;

/// <summary>
/// Translates exceptions thrown from controller actions into the BEST error envelope, so a malformed or refused command returns
/// a conformant 4xx instead of a bare string or an unhandled 500. 5xx exceptions are logged in full and returned as a generic
/// envelope: the detail is in the logs, never on the wire.
/// </summary>
public sealed class BestExceptionFilter(ILogger<BestExceptionFilter> logger) : IAsyncExceptionFilter
{
    public Task OnExceptionAsync(ExceptionContext context)
    {
        var (status, code, message, details) = context.Exception switch
        {
            InvalidPayloadException ex => (ex.StatusCode, "INVALID_PAYLOAD", ex.Message, ex.Details),
            CommandRefusedException ex => (StatusCodes.Status400BadRequest, ex.Code, ex.Message, ex.Details),
            PlatformUnavailableException ex => (StatusCodes.Status503ServiceUnavailable, "UNAVAILABLE", ex.Message, (object?)null),
            _ => (StatusCodes.Status500InternalServerError, "INTERNAL_ERROR", "An unexpected error occurred.", (object?)null)
        };

        if (context.Exception is PlatformUnavailableException)
            logger.LogWarning("Unavailable {Method} {Path}: {Message}", context.HttpContext.Request.Method, context.HttpContext.Request.Path, message);
        else if (status >= 500)
            logger.LogError(context.Exception, "Unhandled error on {Method} {Path}", context.HttpContext.Request.Method, context.HttpContext.Request.Path);
        else
            logger.LogInformation("Rejected {Method} {Path}: {Code} — {Message}", context.HttpContext.Request.Method, context.HttpContext.Request.Path, code, message);

        context.Result = new ObjectResult(BestError.From(code, message, details)) { StatusCode = status };
        context.ExceptionHandled = true;
        return Task.CompletedTask;
    }
}
