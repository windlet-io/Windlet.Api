using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Windlet.Api.Auth;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services;

namespace Windlet.Api.Controllers;

/// <summary>
/// io.best.agents.events: what happens to an account's orders and nodes, for its agents, its person's page and its nodes.
///   GET /events/stream — server-sent events: each fact as a CloudEvent whose correlationid is the order it is of and whose id is
///                         its place in the stream: sent back as Last-Event-ID, the read goes on after it.
///   GET /events        — the newest events, newest first.
/// On the same door as the queries: the account's key or token, the person's session, or a node's key, which reads the stream
/// filtered to what concerns the node (its placements, its stops, its own state). On every keepalive the door asks again
/// whether the credential still opens the account, so a revoked key's stream ends within a bounded time.
/// </summary>
[Authorize(AuthenticationSchemes = ApiKeyAuthenticationHandler.SchemeName + "," + BestTokenAuthenticationHandler.SchemeName + "," + SessionAuthentication.SchemeName + "," + PlatformApiKeyAuthenticationHandler.SchemeName)]
[Route("api/best/tenants/{tenantId}/events")]
[ApiController]
public sealed class EventsController(IEventFeed feed, EventStreams streams, IDataReader reader, AppSettings settings, ILogger<EventsController> logger) : ControllerBase
{
    /// <summary>How often a quiet stream says it is alive, and the door checks the credential still opens the account.</summary>
    public static TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(15);

    private string? CallerNode => User.FindFirst("Node")?.Value;
    /// <summary>The node the credential belongs to, by its id: what a node-addressed event names.</summary>
    private string? CallerNodeId => User.FindFirst("NodeId")?.Value;

    [HttpGet("stream")]
    public async Task<IActionResult> Stream(string tenantId, [FromQuery] string? type, [FromQuery] string? correlationId, [FromQuery] string? source,
        [FromHeader(Name = "Last-Event-ID")] string? lastEventId, CancellationToken ct)
    {
        if (string.Equals(tenantId, settings.PlatformTenantId, StringComparison.OrdinalIgnoreCase)) return NotFound(BestError.From("NOT_FOUND", "The platform has no events stream: open the stream of an account."));
        var person = CommandSenders.AccountOf(User) ?? "platform";
        if (Types(type) is var (types, wrong) && wrong is not null)
            return BadRequest(BestError.From("INVALID_PARAMETER", $"type: {wrong} is not an event this stream carries. The types are {string.Join(", ", BestEvents.Types)}; name one or several, comma-separated."));
        var wantedSource = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        long? after = null;
        if (!string.IsNullOrWhiteSpace(lastEventId))
        {
            if (!long.TryParse(lastEventId.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var offset) || offset == long.MaxValue)
                return BadRequest(BestError.From("INVALID_PARAMETER", "Last-Event-ID: send back the id of the last event this stream gave you (a number), or leave it out to start from now."));
            after = offset;
        }
        if (!feed.IsOn) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The events stream is not available here yet: read with the queries."));
        // The slots are a credential's, not the account's: the person's page, their agent and each node hold their own.
        var credential = CallerNode is { } mine ? $"{person}/node:{mine}" : $"{person}/{User.FindFirst("AuthType")?.Value}";
        using var open = streams.TryOpen(credential);
        if (open is null)
            return StatusCode(StatusCodes.Status429TooManyRequests, BestError.From("TOO_MANY_STREAMS", $"At most {EventStreams.PerPerson} streams are open at once for one credential: close one, then open this again."));

        await using var subscription = await feed.OpenAsync(tenantId, after, ct);
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Accel-Buffering"] = "no";
        await Write($": listening on {tenantId}\n\n", ct);

        var correlation = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId.Trim();
        var node = CallerNodeId;
        var events = subscription.Events;
        var last = after?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var due = DateTime.UtcNow + KeepAlive;
        Task<bool>? waiting = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                waiting ??= events.WaitToReadAsync(ct).AsTask();
                var left = due - DateTime.UtcNow;
                var first = left <= TimeSpan.Zero ? null : await Task.WhenAny(waiting, Task.Delay(left, ct));
                if (first != waiting)
                {
                    if (await ClosedAsync(tenantId) is { } reason)
                    {
                        await Write($": closed: {reason}\n\n", ct);
                        break;
                    }
                    await Write(": keepalive\n\n", ct);
                    due = DateTime.UtcNow + KeepAlive;
                    continue;
                }
                var more = await waiting;
                waiting = null;
                if (!more)
                {
                    await Write(last is null
                        ? ": closed: the stream was interrupted; read the account again with the queries, then open it again\n\n"
                        : $": closed: the stream was interrupted; open it again with Last-Event-ID: {last}\n\n", ct);
                    break;
                }
                while (DateTime.UtcNow < due && events.TryRead(out var told))
                {
                    // Every event moves the place, the filtered-out ones too: a reconnect never reads them again.
                    last = told.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var envelope = told.Envelope;
                    if (!BestEvents.Passes(envelope, types, correlation)) continue;
                    if (wantedSource is not null && !string.Equals(BestEvents.Text(envelope, "source"), wantedSource, StringComparison.Ordinal)) continue;
                    if (node is not null ? !BestEvents.Concerns(envelope, node) : BestEvents.NodeOnly(envelope)) continue;
                    await Write($"id: {told.Id}\ndata: {envelope.ToJsonString()}\n\n", ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The client went away.
        }
        logger.LogInformation("Events stream closed for an account");
        return new EmptyResult();
    }

    /// <summary>GET /events: the newest events of the account the stream still keeps (a day), newest first, filtered as asked.</summary>
    [HttpGet("")]
    public async Task<IActionResult> List(string tenantId, [FromQuery] string? type, [FromQuery] string? correlationId, [FromQuery] string? source,
        [FromQuery] string? from, [FromQuery] string? to, [FromQuery] int? limit, [FromQuery] string? after, CancellationToken ct)
    {
        if (string.Equals(tenantId, settings.PlatformTenantId, StringComparison.OrdinalIgnoreCase)) return NotFound(BestError.From("NOT_FOUND", "The platform has no events: read an account's."));
        if (!string.IsNullOrEmpty(after)) return BadRequest(BestError.From("INVALID_PARAMETER", "after: this log has one page, the newest events (limit, at most 200); there is no next page to ask for."));
        if (limit is < 1 or > 200) return BadRequest(BestError.From("INVALID_PARAMETER", "limit: between 1 and 200."));
        source = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        DateTime? fromAt = null, toAt = null;
        if (!string.IsNullOrWhiteSpace(from) && !TryTime(from, out fromAt)) return BadRequest(BestError.From("INVALID_PARAMETER", "from: an RFC 3339 instant."));
        if (!string.IsNullOrWhiteSpace(to) && !TryTime(to, out toAt)) return BadRequest(BestError.From("INVALID_PARAMETER", "to: an RFC 3339 instant."));
        type = string.IsNullOrWhiteSpace(type) ? null : type.Trim();
        correlationId = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId.Trim();
        var node = CallerNodeId;

        var events = new JsonArray();
        if (!feed.IsOn) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The events are not available here yet: read with the queries."));
        foreach (var told in await feed.NewestAsync(tenantId, 200, ct))
        {
            var envelope = told.Envelope;
            if (type is not null && !string.Equals(BestEvents.Text(envelope, "type"), type, StringComparison.Ordinal)) continue;
            if (correlationId is not null && !string.Equals(BestEvents.Text(envelope, "correlationid"), correlationId, StringComparison.OrdinalIgnoreCase)) continue;
            if (source is not null && !string.Equals(BestEvents.Text(envelope, "source"), source, StringComparison.Ordinal)) continue;
            if (node is not null ? !BestEvents.Concerns(envelope, node) : BestEvents.NodeOnly(envelope)) continue;
            if ((fromAt is not null || toAt is not null) && TryTime(BestEvents.Text(envelope, "time"), out var at) && at is { } when)
            {
                if (fromAt is { } f && when < f) continue;
                if (toAt is { } t && when > t) continue;
            }
            events.Add(envelope.DeepClone());
            if (events.Count == (limit ?? 50)) break;
        }
        return Ok(new JsonObject { ["events"] = events });
    }

    /// <summary>Why the credential may no longer read this account's stream, or null while it may.</summary>
    private async Task<string?> ClosedAsync(string tenantId)
    {
        var authType = User.FindFirst("AuthType")?.Value;
        if (authType == AuthTypes.PlatformApiKey) return null;
        // The account is a snapshot computed under the store's lock: never a live object read on this thread.
        var (read, account) = await reader.TryGetAccountAsync(tenantId);
        if (read && account is null or { ClosedAt: not null }) return "the account is closed";
        var key = Request.Headers[AuthConstants.ApiKeyHeaderName].ToString();
        // Read on the detached snapshot: a keepalive is not a use of the key, so last_used_at is not touched.
        if (read && authType == AuthTypes.ApiKey && key.Length > 0 && !account!.OpensWith(AuthConstants.Sha256Hex(key)))
            return "the key that opened this stream no longer opens the account";
        if (read && authType == AuthTypes.NodeKey && key.Length > 0 && account!.NodeOpenedBy(AuthConstants.Sha256Hex(key)) is null)
            return "the node's key that opened this stream was revoked or replaced";
        if (User.FindFirst("exp")?.Value is { } exp && long.TryParse(exp, out var seconds) && DateTimeOffset.FromUnixTimeSeconds(seconds) < DateTimeOffset.UtcNow)
            return "the sign-in that opened this stream has ended";
        if (authType == AuthTypes.BestToken && !BestAccessToken.TryValidate(BearerOrQueryToken(), settings.BestAuth.TokenSigningSecret, DateTimeOffset.UtcNow, out _))
            return "the access token that opened this stream has expired: exchange the key for a new one, and open it again with Last-Event-ID";
        return null;
    }

    private string BearerOrQueryToken()
    {
        var authorization = Request.Headers.Authorization.ToString();
        return authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization["Bearer ".Length..].Trim() : Request.Query["access_token"].ToString();
    }

    private static (IReadOnlySet<string>? Types, string? Wrong) Types(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return (null, null);
        var asked = type.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var wrong = asked.FirstOrDefault(t => !BestEvents.Types.Contains(t, StringComparer.Ordinal));
        return wrong is null ? (asked.ToHashSet(StringComparer.Ordinal), null) : (null, wrong);
    }

    private static bool TryTime(string? raw, out DateTime? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        if (!DateTime.TryParse(raw, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)) return false;
        value = t;
        return true;
    }

    private async Task Write(string text, CancellationToken ct)
    {
        await Response.WriteAsync(text, ct);
        await Response.Body.FlushAsync(ct);
    }
}

/// <summary>How many events streams a credential holds open on this host: a few, never one per stray reconnect.</summary>
public sealed class EventStreams
{
    public const int PerPerson = 4;
    private readonly ConcurrentDictionary<string, int> _open = new(StringComparer.OrdinalIgnoreCase);

    public IDisposable? TryOpen(string person)
    {
        var now = _open.AddOrUpdate(person, 1, (_, n) => n + 1);
        if (now <= PerPerson) return new Place(this, person);
        Release(person);
        return null;
    }

    private void Release(string person)
    {
        if (_open.AddOrUpdate(person, 0, (_, n) => n - 1) <= 0) _open.TryRemove(new KeyValuePair<string, int>(person, 0));
    }

    private sealed class Place(EventStreams streams, string person) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) streams.Release(person);
        }
    }
}
