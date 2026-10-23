using Contracts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Services;

namespace Api.Baas.Filters;

/// <summary>
/// Translates exceptions thrown from controller actions into the BEST standard error envelope
/// (error.json) so a malformed or rejected command returns a conformant 4xx instead of a bare
/// string or an unhandled 500. 5xx exceptions are logged in full and returned as a generic envelope —
/// the detail is in the logs, never on the wire.
/// </summary>
public sealed class BestExceptionFilter(ILogger<BestExceptionFilter> logger) : IAsyncExceptionFilter
{
    public Task OnExceptionAsync(ExceptionContext context)
    {
        var (status, code, message, details) = context.Exception switch
        {
            InvalidPayloadException ex   => (ex.StatusCode, "INVALID_PAYLOAD", ex.Message, ex.Details),
            _                            => (StatusCodes.Status500InternalServerError, "INTERNAL_ERROR", "An unexpected error occurred.", (object?)null)
        };

        if (status >= 500)
            logger.LogError(context.Exception, "Unhandled error on {Method} {Path}", context.HttpContext.Request.Method, context.HttpContext.Request.Path);
        else
            logger.LogInformation("Rejected {Method} {Path}: {Code} — {Message}", context.HttpContext.Request.Method, context.HttpContext.Request.Path, code, message);

        context.Result = new ObjectResult(BestError.From(code, message, details)) { StatusCode = status };
        context.ExceptionHandled = true;
        return Task.CompletedTask;
    }
}
