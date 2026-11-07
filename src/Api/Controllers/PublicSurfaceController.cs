using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Windlet.Api.Services;
using Windlet.Contracts;
using Windlet.Services;

namespace Windlet.Api.Controllers;

/// <summary>
/// THE PUBLIC SURFACE. Route base: /api/best/public, the service the root manifest declares with
/// <c>"authentication": { "type": "none" }</c>. It answers without a credential: the menu, and what a person should hear before
/// they approve an agent. Queries, and an events stream that tells the menu as it changes (spec#278): an agent obtains its
/// credential at the device authorization endpoint, which is not a BEST operation, and nothing of an account is ever served here.
/// </summary>
[AllowAnonymous]
[Route(PublicPath)]
[ApiController]
[EnableRateLimiting("public-read")]
public class PublicSurfaceController(IQueryEndpoint queryEndpoint, LiveTelemetry live, EventStreams streams, ILogger<PublicSurfaceController> logger) : ControllerBase
{
    public const string PublicPath = "api/best/public";

    private string BaseUrl => $"{Request.Scheme}://{Request.Host}/{PublicPath}";

    [HttpGet("")]
    public IActionResult Index() => Ok(new
    {
        service = WellKnownController.PublicServiceId,
        paths = new { queries = $"{BaseUrl}/queries", events = $"{BaseUrl}/events", stream = $"{BaseUrl}/events/stream" },
        note = "The menu and the onboarding facts, with no credential, and the menu told as it changes on the events stream. Everything of an account is on that account's own surface, with its key or the person's session."
    });

    /// <summary>GET /events: the public surface's event log, which holds nothing: it tells no fact, and its telemetry is never kept.</summary>
    [HttpGet("events")]
    public IActionResult Events() => Ok(new { events = Array.Empty<object>(), note = "The public surface tells no fact: its stream carries the menu as telemetry, which is never kept. Open the stream to follow the menu." });

    /// <summary>
    /// GET /events/stream: server-sent events, the menu as get-menu answers a caller with no credential (no counts), as it stands when
    /// the stream opens and each time it changes. Telemetry only: no fact, no id, nothing to resume from, so a reconnect gets the menu
    /// again at once. A few at once from one address, and a bounded number on the host.
    /// </summary>
    [HttpGet("events/stream")]
    public async Task<IActionResult> Stream(CancellationToken ct)
    {
        using var onHost = streams.TryOpen(EventStreams.Public, EventStreams.PublicOnHost);
        if (onHost is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "Every public stream this host keeps is open: read get-menu, and open the stream again in a minute."));
        using var fromAddress = streams.TryOpen($"{EventStreams.Public}:{EventStreams.AddressOf(HttpContext.Connection.RemoteIpAddress)}", EventStreams.PublicPerAddress);
        if (fromAddress is null)
            return StatusCode(StatusCodes.Status429TooManyRequests, BestError.From("TOO_MANY_STREAMS", $"At most {EventStreams.PublicPerAddress} public streams are open at once from one address: close one, then open this again."));

        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Accel-Buffering"] = "no";
        using var listener = live.ListenOpen();
        var envelopes = listener.Envelopes;
        Task<bool>? hearing = null;
        try
        {
            await Write(": listening on the menu\n\n", ct);
            while (!ct.IsCancellationRequested)
            {
                hearing ??= envelopes.WaitToReadAsync(ct).AsTask();
                if (await Task.WhenAny(hearing, Task.Delay(EventsController.KeepAlive, ct)) != hearing)
                {
                    await Write(": keepalive\n\n", ct);
                    continue;
                }
                var more = await hearing;
                hearing = null;
                if (!more) break;
                while (envelopes.TryRead(out var envelope)) await Write($"data: {envelope.ToJsonString()}\n\n", ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The viewer went away.
        }
        logger.LogInformation("The public events stream closed");
        return new EmptyResult();
    }

    private async Task Write(string text, CancellationToken ct)
    {
        await Response.WriteAsync(text, ct);
        await Response.Body.FlushAsync(ct);
    }

    [HttpGet("queries")]
    public IActionResult GetQueryCatalogue() => Ok(new
    {
        queries = queryEndpoint.GetCatalogue(string.Empty, $"{BaseUrl}/queries", QueryLanes.Public).ToArray()
    });

    [HttpGet("queries/{schema}/{version}")]
    public IActionResult GetQuerySchema(string schema, string version)
    {
        var json = queryEndpoint.GetSchema(schema, version, QueryLanes.Public);
        return json is null
            ? NotFound(BestError.From("SCHEMA_NOT_FOUND", $"No query schema found for '{schema}/{version}' on the public surface."))
            // No credential sends a command here, so no recipe is published to link: the public surface has no workflows.
            : Content(ServedSchema.Query(json, schema, BestWorkflowCatalogue.WorkflowsBy("query", (_, _) => false)), "application/schema+json");
    }

    [HttpGet("queries/{schema}")]
    public async Task<IActionResult> ExecuteQuery(string schema)
    {
        var parameters = Request.Query.ToDictionary(kv => kv.Key, kv => (string?)kv.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        // A header-constrained client carries its token on every request (RFC 6750 §2.3): the door's, never the query's, here as on an account's surface.
        parameters.Remove("access_token");
        var result = await queryEndpoint.ExecuteAsync(string.Empty, schema, parameters, QueryLanes.Public);
        if (result.IsError) return StatusCode(result.Status, BestError.From(result.ErrorCode!, result.ErrorMessage!));
        return Ok(result.Data);
    }
}
