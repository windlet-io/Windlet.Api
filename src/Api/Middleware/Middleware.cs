using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Windlet.Contracts.Model;

namespace Windlet.Api.Middleware;

/// <summary>Unhandled exceptions → 500 JSON; an SSE response that already started is aborted instead (JSON in an event stream would corrupt it).</summary>
public class ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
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
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(Contracts.BestError.From("INTERNAL_ERROR", "An unexpected error occurred."));
        }
    }
}

/// <summary>Per-address consecutive authentication failures: 429 once the limit is reached within the window. The built-in rate limiter cannot observe 401s.</summary>
public class AuthFailThrottleMiddleware(RequestDelegate next, ILogger<AuthFailThrottleMiddleware> logger, RateLimitSettings settings)
{
    private readonly Windlet.Services.AuthFailLedger _ledger = new(settings.AuthFailPermitLimit, TimeSpan.FromSeconds(settings.AuthFailWindowSeconds));

    public async Task InvokeAsync(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (_ledger.BlockedFor(ip, DateTime.UtcNow) is { } wait)
        {
            logger.LogInformation("Rate limit: IP {IP} is blocked due to too many auth failures", ip);
            context.Response.StatusCode = (int)HttpStatusCode.TooManyRequests;
            context.Response.Headers.RetryAfter = ((int)wait.TotalSeconds + 1).ToString();
            return;
        }

        await next(context);

        if (_ledger.Record(ip, context.Response.StatusCode == (int)HttpStatusCode.Unauthorized, DateTime.UtcNow))
            logger.LogInformation("Rate limit: IP {IP} blocked for {Seconds}s after {Count} auth failures", ip, settings.AuthFailWindowSeconds, settings.AuthFailPermitLimit);
    }
}

/// <summary>
/// Logs every request line (GET: line only; POST/PUT: with body) and every non-success response WITH its body, each body cut at
/// <see cref="LoggedBodyLength"/>. Credential
/// hygiene: <c>access_token=</c>, an order token under any name it may be sent by, and any value that reads as one are redacted from logged query strings; the token and device POST bodies (a secret, a label a
/// person reads) are never logged; a code a person typed is redacted; the key a 201 answers once is redacted. The event stream
/// bypasses the capture: a buffered stream emits nothing until it closes.
/// </summary>
public class RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> logger)
{
    private static readonly Regex Secrets = new("((?:^|[?&])(?:token|(?:[$]|%24)?order_token|x-order-token)=|access_token=|device_code=|client_secret=|userCode=|=(?=wot_))[^&]*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SecretsInBody = new("(\"(?:UserCode|access_token|ProviderKey)\"\\s*:\\s*\")[^\"]*\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    /// <summary>A request record without its secrets: a key answered once, the code a person typed, a person's own model key.</summary>
    public static string SafeBody(string body) => SecretsInBody.Replace(body, "$1[REDACTED]\"");

    /// <summary>How much of a body a request or response record keeps: a command's envelope fits; a megabyte a caller sends never becomes one log line.</summary>
    public const int LoggedBodyLength = 4096;

    /// <summary>A body as it is logged: its secrets redacted over the whole of it first, then cut at <see cref="LoggedBodyLength"/>, saying how much was left out.</summary>
    public static string LoggedBody(string body)
    {
        var safe = SafeBody(body);
        if (safe.Length <= LoggedBodyLength) return safe;
        var kept = char.IsHighSurrogate(safe[LoggedBodyLength - 1]) ? LoggedBodyLength - 1 : LoggedBodyLength;
        return $"{safe[..kept]}… ({safe.Length - kept} more characters not logged)";
    }
    public static string SafeQuery(string? queryString) => Secrets.Replace(queryString ?? string.Empty, "$1[REDACTED]");
    private static string SafeQuery(HttpContext context) => SafeQuery(context.Request.QueryString.Value);

    /// <summary>Where a request's body is a secret (a token endpoint's grant, a node's onboarding token) or a customer's details (the payment provider's notification): its body is never logged.</summary>
    public static bool IsSecretBearing(PathString path) =>
        // Matched the way routing matches it: a trailing slash reaches the same endpoint.
        (path.Value?.TrimEnd('/') ?? string.Empty) is var p
        && (p.Equals(Controllers.BestAuthController.TokenPath, StringComparison.OrdinalIgnoreCase)
            || p.Equals(Controllers.RegistryTokenController.TokenPath, StringComparison.OrdinalIgnoreCase)
            || p.Equals(Controllers.DeviceAuthorizationController.DevicePath, StringComparison.OrdinalIgnoreCase)
            || p.Equals(Windlet.Services.Platform.NodeOnboarding.ClaimPath, StringComparison.OrdinalIgnoreCase)
            || p.Equals(Windlet.Services.Platform.PaymentWebhook.Path, StringComparison.OrdinalIgnoreCase));

    /// <summary>GET /api/best/tenants/{tenantId}/events/stream, or the public surface's /api/best/public/events/stream, matched the way routing matches it.</summary>
    public static bool IsEventStream(PathString path) =>
        (path.StartsWithSegments("/api/best/tenants", StringComparison.OrdinalIgnoreCase, out var rest)
            && rest.Value?.TrimEnd('/').Split('/') is ["", { Length: > 0 }, var events, var stream]
            && events.Equals("events", StringComparison.OrdinalIgnoreCase) && stream.Equals("stream", StringComparison.OrdinalIgnoreCase))
        || (path.Value?.TrimEnd('/') ?? string.Empty).Equals($"/{Controllers.PublicSurfaceController.PublicPath}/events/stream", StringComparison.OrdinalIgnoreCase);

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.Equals("/healthz", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        if (IsEventStream(context.Request.Path))
        {
            logger.LogInformation("GET Request: {Path}{QueryString} from {RemoteIp} (an event stream — passed through)", context.Request.Path, SafeQuery(context), context.Connection.RemoteIpAddress);
            var original = context.Response.Body;
            await using var held = new HeldUntilStreaming(context.Response, original);
            context.Response.Body = held;
            try
            {
                await next(context);
                await held.ReleaseAsync();
            }
            finally
            {
                context.Response.Body = original;
            }
            return;
        }

        if (Controllers.ConsoleController.IsTurn(context.Request.Path))
        {
            logger.LogInformation("{Method} Request: {Path} from {RemoteIp} (a Console turn: its conversation is not logged, its stream passed through)", context.Request.Method, context.Request.Path, context.Connection.RemoteIpAddress);
            var original = context.Response.Body;
            await using var held = new HeldUntilStreaming(context.Response, original);
            context.Response.Body = held;
            try
            {
                await next(context);
                await held.ReleaseAsync();
            }
            finally
            {
                context.Response.Body = original;
            }
            return;
        }

        if (context.Request.Method == HttpMethods.Get)
        {
            logger.LogInformation("GET Request: {Path}{QueryString} from {RemoteIp}", context.Request.Path, SafeQuery(context), context.Connection.RemoteIpAddress);
        }
        else if (IsSecretBearing(context.Request.Path))
        {
            logger.LogInformation("{Method} Request: {Path} from {RemoteIp} (secret-bearing — body not logged)", context.Request.Method, context.Request.Path, context.Connection.RemoteIpAddress);
        }
        else if (context.Request.Method == HttpMethods.Post || context.Request.Method == HttpMethods.Put)
        {
            context.Request.EnableBuffering();
            var body = await new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true).ReadToEndAsync();
            context.Request.Body.Position = 0;
            logger.LogInformation("{Method} Request: {Path}{QueryString} from {RemoteIp} Body: {Body}", context.Request.Method, context.Request.Path, SafeQuery(context), context.Connection.RemoteIpAddress, LoggedBody(body));
        }

        var originalBody = context.Response.Body;
        try
        {
            using var responseBody = new MemoryStream();
            context.Response.Body = responseBody;

            await next(context);

            if (context.Response.StatusCode >= 400)
            {
                context.Response.Body.Seek(0, SeekOrigin.Begin);
                var responseText = await new StreamReader(context.Response.Body).ReadToEndAsync();
                context.Response.Body.Seek(0, SeekOrigin.Begin);
                if (context.Response.StatusCode >= 500)
                    logger.LogError("Response {Status} for {Method} {Path}{QueryString}: {Response}", context.Response.StatusCode, context.Request.Method, context.Request.Path, SafeQuery(context), LoggedBody(responseText));
                else
                    logger.LogInformation("Response {Status} for {Method} {Path}{QueryString}: {Response}", context.Response.StatusCode, context.Request.Method, context.Request.Path, SafeQuery(context), LoggedBody(responseText));
            }

            context.Response.Body.Seek(0, SeekOrigin.Begin);
            await responseBody.CopyToAsync(originalBody);
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }
}

/// <summary>
/// A response body held in memory until the endpoint declares <c>text/event-stream</c>: from then on it is the connection's
/// own, every flush reaching the client. A response that never declares it is written once, at the end.
/// </summary>
public sealed class HeldUntilStreaming(HttpResponse response, Stream original) : Stream
{
    private readonly MemoryStream _held = new();
    private bool _streaming;

    private bool Streaming
    {
        get
        {
            if (!_streaming && response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
            {
                _streaming = true;
                _held.Position = 0;
                _held.CopyTo(original);
                _held.SetLength(0);
            }
            return _streaming;
        }
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Streaming) await original.WriteAsync(buffer, cancellationToken);
        else await _held.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (Streaming) original.Write(buffer, offset, count);
        else _held.Write(buffer, offset, count);
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Streaming ? original.FlushAsync(cancellationToken) : Task.CompletedTask;
    public override void Flush() { if (Streaming) original.Flush(); }

    public async Task ReleaseAsync()
    {
        if (_streaming || _held.Length == 0) return;
        _held.Position = 0;
        await _held.CopyToAsync(original);
        _held.SetLength(0);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _held.Dispose();
        base.Dispose(disposing);
    }
}
