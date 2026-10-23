using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Api.Baas.Auth;
using Contracts;
using Contracts.Model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Services;

namespace Api.Baas.Controllers;

/// <summary>
/// io.best.agents.events (Synion.Docs#100): what changes in an account, for its agents.
///   GET /events/stream — server-sent events: every change the studio tells the account's people, as an untyped CloudEvent whose
///                         correlationid is the stream it is of (the correlationId a command was answered with) and whose id is
///                         its place in the change stream: sent back as Last-Event-ID, the read goes on after it (a day is kept).
///   GET /events        — the account's history (list-changes) as CloudEvents, newest first.
/// On the same door as the queries: an agent's key or BEST token, or the person's session, on their own account or a workspace they
/// are a member of (TenantAuthorizationFilter); and on every keepalive the door asks again whether they still may read it.
/// </summary>
[Authorize(AuthenticationSchemes = "ApiKey,BestToken," + SessionAuthentication.SchemeName)]
[Route("api/best/tenants/{tenantId}/events")]
[ApiController]
public sealed class EventsController(IEventFeed feed, ILiveReadings live, EventStreams streams, IQueryEndpoint queries, IDataReader reader, AppSettings settings, ILogger<EventsController> logger) : ControllerBase
{
    /// <summary>How often a quiet stream says it is alive, and the door checks the person may still listen.</summary>
    public static TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(15);

    [HttpGet("stream")]
    public async Task<IActionResult> Stream(string tenantId, [FromQuery] string? type, [FromQuery] string? correlationId, [FromQuery] string? source,
        [FromHeader(Name = "Last-Event-ID")] string? lastEventId, CancellationToken ct)
    {
        if (string.Equals(tenantId, settings.PlatformTenantId, StringComparison.OrdinalIgnoreCase)) return NotFound(BestError.From("NOT_FOUND", "The platform has no events stream: open the stream of an account."));
        if (WorkspaceAccess.PersonOf(User) is not { Length: > 0 } person) return Unauthorized();
        if (Types(type) is var (types, wrong) && wrong is not null)
            return BadRequest(BestError.From("INVALID_PARAMETER", $"type: {wrong} is not an event this stream carries. The types are {string.Join(", ", BestEvents.Types)}; name one or several, comma-separated."));
        if (!string.IsNullOrWhiteSpace(source) && !string.Equals(source.Trim(), BestEvents.Source, StringComparison.Ordinal))
            return BadRequest(BestError.From("INVALID_PARAMETER", $"source: every event here comes from {BestEvents.Source}; name that, or leave source out."));
        long? after = null;
        if (!string.IsNullOrWhiteSpace(lastEventId))
        {
            if (!long.TryParse(lastEventId.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var offset) || offset == long.MaxValue)
                return BadRequest(BestError.From("INVALID_PARAMETER", "Last-Event-ID: send back the id of the last event this stream gave you (a number), or leave it out to start from now."));
            after = offset;
        }
        if (!feed.IsOn) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The events stream is not available here yet: read with the queries."));
        using var open = streams.TryOpen(person);
        if (open is null)
            return StatusCode(StatusCodes.Status429TooManyRequests, BestError.From("TOO_MANY_STREAMS", $"At most {EventStreams.PerPerson} streams are open at once for one person: close one, then open this again."));

        IEventSubscription subscription;
        try
        {
            subscription = await feed.OpenAsync(tenantId, after, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Events stream: the change stream could not be opened ({Reason})", e.GetBaseException().Message);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The events stream cannot be read right now: read with the queries, and open it again in a moment."));
        }
        await using var _ = subscription;
        // A running job's readings (Sudio.Docs#144), never stored: heard while the stream is open, never replayed, so written without an id.
        await using var readings = await live.FollowAsync(tenantId, ct);
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Accel-Buffering"] = "no";
        // Listening now: a command sent after this line is heard.
        await Write($": listening on {tenantId}\n\n", ct);

        var correlation = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId.Trim();
        var changes = subscription.Changes;
        var last = after?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var due = DateTime.UtcNow + KeepAlive;
        Task<bool>? waiting = null;
        Task<bool>? heard = null;
        var hearing = readings is not null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                waiting ??= changes.WaitToReadAsync(ct).AsTask();
                if (hearing) heard ??= readings!.Readings.WaitToReadAsync(ct).AsTask();
                var left = due - DateTime.UtcNow;
                var first = left <= TimeSpan.Zero ? null : await Task.WhenAny(heard is null ? [waiting, Task.Delay(left, ct)] : [waiting, heard, Task.Delay(left, ct)]);
                if (first is not null && first == heard)
                {
                    var stillOpen = await heard!;
                    heard = null;
                    if (!stillOpen) { hearing = false; continue; }
                    while (readings!.Readings.TryRead(out var reading))
                    {
                        var envelope = BestEvents.Envelope(reading);
                        if (BestEvents.Passes(envelope, types, correlation)) await Write($"data: {envelope.ToJsonString()}\n\n", ct);
                    }
                    continue;
                }
                if (first != waiting)
                {
                    // The stream is read from a log, not through the hub's groups: who may read it is asked again here, every
                    // KeepAlive however busy the account is.
                    if (await ClosedAsync(person, tenantId) is { } reason)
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
                        ? ": closed: the stream was interrupted before any change came; read the account again with the queries, then open it again\n\n"
                        : $": closed: the stream was interrupted; open it again with Last-Event-ID: {last}\n\n", ct);
                    break;
                }
                while (DateTime.UtcNow < due && changes.TryRead(out var change))
                {
                    var envelope = BestEvents.Envelope(change);
                    // Every change moves the place, the filtered-out ones too: a reconnect never reads them again.
                    last = change.Offset?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? last;
                    if (!BestEvents.Passes(envelope, types, correlation)) continue;
                    await Write($"id: {envelope["id"]}\ndata: {envelope.ToJsonString()}\n\n", ct);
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

    /// <summary>GET /events: the account's history (list-changes) as BEST events, newest first, filtered as asked.</summary>
    [HttpGet("")]
    public async Task<IActionResult> List(string tenantId, [FromQuery] string? type, [FromQuery] string? correlationId, [FromQuery] string? source,
        [FromQuery] DateTime? from, [FromQuery] DateTime? to, [FromQuery] int? limit, [FromQuery] string? after)
    {
        if (string.Equals(tenantId, settings.PlatformTenantId, StringComparison.OrdinalIgnoreCase)) return NotFound(BestError.From("NOT_FOUND", "The platform has no events: read an account's."));
        if (!string.IsNullOrEmpty(after)) return BadRequest(BestError.From("INVALID_PARAMETER", "after: this log has one page, the newest changes (limit, at most 200); there is no next page to ask for."));
        if (limit is < 1 or > 200) return BadRequest(BestError.From("INVALID_PARAMETER", "limit: between 1 and 200."));
        if (!string.IsNullOrWhiteSpace(source) && !string.Equals(source.Trim(), BestEvents.Source, StringComparison.Ordinal))
            return BadRequest(BestError.From("INVALID_PARAMETER", $"source: every event here comes from {BestEvents.Source}; name that, or leave source out."));
        type = string.IsNullOrWhiteSpace(type) ? null : type.Trim();
        correlationId = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId.Trim();
        var filtered = type is not null || correlationId is not null || from is not null || to is not null;
        // A filter searches the newest 200 (all list-changes reads), then the limit applies: never a filter on a page already cut.
        var parameters = new Dictionary<string, string?> { ["limit"] = (filtered ? 200 : limit ?? 50).ToString(), [QueryEndpoint.CallerParameter] = WorkspaceAccess.PersonOf(User) };
        var result = await queries.ExecuteAsync(tenantId, "list-changes", parameters, QueryLanes.Tenant);
        if (result.IsError) return BadRequest(BestError.From(result.ErrorCode!, result.ErrorMessage!));

        var rows = System.Text.Json.JsonSerializer.SerializeToNode(result.Data, System.Text.Json.JsonSerializerOptions.Web)?["changes"] as JsonArray ?? [];
        var events = new JsonArray();
        foreach (var row in rows.OfType<JsonObject>())
        {
            DateTime? at = row["at"] is JsonValue when && when.TryGetValue<DateTime>(out var moment) ? moment.ToUniversalTime() : null;
            var kind = Text(row, "event") ?? Text(row, "command");
            if (kind is null || (type is not null && !string.Equals(kind, type, StringComparison.Ordinal))) continue;
            if (correlationId is not null && !string.Equals(Text(row, "correlationId"), correlationId, StringComparison.OrdinalIgnoreCase)) continue;
            if (from is { } f && at < f.ToUniversalTime() || to is { } t && at > t.ToUniversalTime()) continue;
            var envelope = new JsonObject
            {
                ["specversion"] = "1.0", ["id"] = Text(row, "id") ?? Guid.NewGuid().ToString(), ["source"] = BestEvents.Source, ["type"] = kind,
                ["datacontenttype"] = "application/json", ["time"] = at?.ToString("O"),
                ["data"] = new JsonObject { ["command"] = Text(row, "command"), ["who"] = row["who"]?.DeepClone(), ["projectId"] = Text(row, "projectId"), ["productionId"] = Text(row, "productionId") }
            };
            if (Text(row, "correlationId") is { } correlation) envelope["correlationid"] = correlation;
            events.Add(envelope);
            if (events.Count == (limit ?? 50)) break;
        }
        return Ok(new JsonObject { ["events"] = events });
    }

    /// <summary>
    /// Why the person may no longer read this account's stream, or null while they may: their account closed, the key that opened it
    /// replaced or revoked, the sign-in that opened it expired, or (a workspace) they are no longer in it. A read that fails says
    /// nothing: the stream goes on until the next keepalive asks again.
    /// </summary>
    private async Task<string?> ClosedAsync(string person, string tenantId)
    {
        var (read, profile) = await reader.TryGetUserProfileAsync(person);
        if (read && profile is null or { ClosedAt: not null }) return "your account is closed";
        if (read && User.FindFirst("AuthType")?.Value == "ApiKey" && Request.Headers[AuthConstants.ApiKeyHeaderName].ToString() is { Length: > 0 } key
            && !string.Equals(profile!.Hash, AuthConstants.Sha256Hex(key), StringComparison.OrdinalIgnoreCase))
            return "the key that opened this stream no longer opens the account";
        if (User.FindFirst("exp")?.Value is { } exp && long.TryParse(exp, out var seconds) && DateTimeOffset.FromUnixTimeSeconds(seconds) < DateTimeOffset.UtcNow)
            return "the sign-in that opened this stream has ended";
        if (User.FindFirst("AuthType")?.Value == "BestToken" && !BestAccessToken.TryValidate(BearerOrQueryToken(), settings.BestAuth.TokenSigningSecret, DateTimeOffset.UtcNow, out _))
            return "the access token that opened this stream has expired: exchange the key for a new one, and open it again with Last-Event-ID";
        if (!string.Equals(tenantId, person, StringComparison.OrdinalIgnoreCase) && await WorkspaceAccess.RoleAsync(reader, person, tenantId) is (true, null))
            return "you are no longer in this workspace";
        return null;
    }

    /// <summary>The access token the request came with, as the BEST token handler reads it: the bearer header, else access_token.</summary>
    private string BearerOrQueryToken()
    {
        var authorization = Request.Headers.Authorization.ToString();
        return authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization["Bearer ".Length..].Trim() : Request.Query["access_token"].ToString();
    }

    /// <summary>The types asked for, or the one that is not a type.</summary>
    private static (IReadOnlySet<string>? Types, string? Wrong) Types(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return (null, null);
        var asked = type.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var wrong = asked.FirstOrDefault(t => !BestEvents.Types.Contains(t, StringComparer.Ordinal));
        return wrong is null ? (asked.ToHashSet(StringComparer.Ordinal), null) : (null, wrong);
    }

    private async Task Write(string text, CancellationToken ct)
    {
        await Response.WriteAsync(text, ct);
        await Response.Body.FlushAsync(ct);
    }

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}

/// <summary>How many events streams a person holds open on this host: a few, never one per stray reconnect.</summary>
public sealed class EventStreams
{
    public const int PerPerson = 4;
    private readonly ConcurrentDictionary<string, int> _open = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A place for one more stream, released when disposed; null when the person already holds <see cref="PerPerson"/>.</summary>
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
