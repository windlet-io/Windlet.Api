using Contracts.Model;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Api.Baas.Middleware;

/// <summary>Unhandled exceptions → 500 JSON; an SSE response that already started is aborted instead
/// (writing JSON into an event stream would corrupt it).</summary>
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

/// <summary>
/// Tracks per-IP consecutive authentication failures and returns 429 once the configured limit is
/// reached within the rolling window. Complements the built-in rate limiter, which cannot observe 401s.
/// </summary>
public class AuthFailThrottleMiddleware(RequestDelegate next, ILogger<AuthFailThrottleMiddleware> logger, RateLimitSettings settings)
{
    private readonly global::Services.AuthFailLedger _ledger = new(settings.AuthFailPermitLimit, TimeSpan.FromSeconds(settings.AuthFailWindowSeconds));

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

        // A connector's first call carries no credential by design: its 401 is the invitation to sign in, not a failure.
        var refused = context.Response.StatusCode == (int)HttpStatusCode.Unauthorized && !context.Items.ContainsKey(Api.Baas.Controllers.McpController.ChallengeItem);
        if (_ledger.Record(ip, refused, DateTime.UtcNow))
            logger.LogInformation("Rate limit: IP {IP} blocked for {Seconds}s after {Count} auth failures", ip, settings.AuthFailWindowSeconds, settings.AuthFailPermitLimit);
    }
}

/// <summary>
/// Logs every request line (GET: line only; POST/PUT: with body) and every non-success response WITH
/// its body. Credential hygiene (BEST 0.9.8): <c>access_token=</c> is redacted from logged query
/// strings and the token-exchange POST body (it carries the long-lived key) is never logged. SSE
/// streams bypass the response capture — a buffered stream emits nothing until it closes.
/// </summary>
public class RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> logger)
{
    private static readonly Regex AccessToken = new("(access_token=|device_code=|client_secret=|registrationId=)[^&]*", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    /// <summary>The code an agent showed its person is the second factor of a decision: a logged body keeps it out (Synion.Docs#93).</summary>
    private static readonly Regex UserCodeInBody = new("(\"UserCode\"\\s*:\\s*\")[^\"]*\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static string SafeBody(string body) => UserCodeInBody.Replace(body, "$1[REDACTED]\"");

    private static string SafeQuery(HttpContext context) =>
        AccessToken.Replace(context.Request.QueryString.Value ?? string.Empty, "$1[REDACTED]");

    /// <summary>The token request carries a secret; the device authorization request carries the label a person will read — neither is logged.</summary>
    private static bool IsTokenExchange(HttpContext context) =>
        context.Request.Path.Equals(Controllers.BestAuthController.TokenPath, StringComparison.OrdinalIgnoreCase)
        || context.Request.Path.Equals(Controllers.DeviceAuthorizationController.DevicePath, StringComparison.OrdinalIgnoreCase)
        || context.Request.Path.Equals(Controllers.AdminDeviceAuthorizationController.DevicePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>A request-registration body carries the device code (its CorrelationId) — never logged.</summary>
    /// <summary>GET /api/best/tenants/{tenantId}/events/stream, matched the way routing matches it.</summary>
    public static bool IsEventStream(PathString path) =>
        path.StartsWithSegments("/api/best/tenants", StringComparison.OrdinalIgnoreCase, out var rest)
        && rest.Value?.TrimEnd('/').Split('/') is ["", { Length: > 0 }, var events, var stream]
        && events.Equals("events", StringComparison.OrdinalIgnoreCase) && stream.Equals("stream", StringComparison.OrdinalIgnoreCase);

    private static bool IsPublicOnboarding(HttpContext context) =>
        context.Request.Path.StartsWithSegments("/api/best/tenants/" + Contracts.Model.Accounting.PublicTenant.Id, StringComparison.OrdinalIgnoreCase);

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.Equals("/healthz", StringComparison.OrdinalIgnoreCase))
        {
            await next(context);
            return;
        }

        // The hosted MCP endpoint is a pipe: its bodies are the person's conversation with their assistant (never logged),
        // and its answer may be an event stream, which a captured response would hold back until it ended.
        if (context.Request.Path.Equals(Controllers.ConnectorAuthController.McpPath, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation("{Method} Request: {Path} from {RemoteIp} (piped — body not logged)", context.Request.Method, context.Request.Path, context.Connection.RemoteIpAddress);
            await next(context);
            return;
        }

        // The BEST events stream (Synion.Docs#100) never ends on its own: captured, nothing of it would ever reach the agent. It is
        // held only until the endpoint declares the event stream: a refusal before that (a 401 that several schemes challenge in
        // turn, each setting the status) is written as any other answer is.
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

        if (context.Request.Method == HttpMethods.Get)
        {
            logger.LogInformation("GET Request: {Path}{QueryString} from {RemoteIp}", context.Request.Path, SafeQuery(context), context.Connection.RemoteIpAddress);
        }
        else if (IsTokenExchange(context) || IsPublicOnboarding(context))
        {
            logger.LogInformation("{Method} Request: {Path} from {RemoteIp} (secret-bearing — body not logged)", context.Request.Method, context.Request.Path, context.Connection.RemoteIpAddress);
        }
        else if (context.Request.Method == HttpMethods.Post || context.Request.Method == HttpMethods.Put)
        {
            context.Request.EnableBuffering();
            var body = await new StreamReader(context.Request.Body, Encoding.UTF8, leaveOpen: true).ReadToEndAsync();
            context.Request.Body.Position = 0;
            logger.LogInformation("{Method} Request: {Path}{QueryString} from {RemoteIp} Body: {Body}", context.Request.Method, context.Request.Path, SafeQuery(context), context.Connection.RemoteIpAddress, SafeBody(body));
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
                    logger.LogError("Response {Status} for {Method} {Path}{QueryString}: {Response}", context.Response.StatusCode, context.Request.Method, context.Request.Path, SafeQuery(context), responseText);
                else
                    logger.LogInformation("Response {Status} for {Method} {Path}{QueryString}: {Response}", context.Response.StatusCode, context.Request.Method, context.Request.Path, SafeQuery(context), responseText);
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
/// A response body held in memory until the endpoint declares <c>text/event-stream</c> (Synion.Docs#100): from then on it is the
/// connection's own, every flush reaching the client. A response that never declares it is written once, at the end.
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

    /// <summary>What was held and never streamed goes out as the whole answer.</summary>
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
