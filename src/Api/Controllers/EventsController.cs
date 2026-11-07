using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Windlet.Api.Auth;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Api.Controllers;

/// <summary>
/// io.best.agents.events: what happens to an account's orders and nodes, for its agents, its person's page and its nodes; on the
/// admin lane (the platform tenant's route) an administrator's credential reads the admin feed instead, every account's orders and
/// nodes (<see cref="AdminFeed.Tenant"/>), and no other credential does.
///   GET /events/stream — server-sent events: each fact as a CloudEvent whose correlationid is the order it is of and whose id is
///                         its place in the stream: sent back as Last-Event-ID, the read goes on after it.
///   GET /events        — the newest events, newest first.
/// On the same door as the queries: the account's key or token, the person's session, or a node's key, which reads the stream
/// filtered to what concerns the node (its placements, its stops, its own state). On every keepalive the door asks again
/// whether the credential still opens the account (an administrator's, whether they are still one), so a revoked key's stream ends
/// within a bounded time.
/// </summary>
[Authorize(AuthenticationSchemes = ApiKeyAuthenticationHandler.SchemeName + "," + BestTokenAuthenticationHandler.SchemeName + "," + SessionAuthentication.SchemeName + "," + PlatformApiKeyAuthenticationHandler.SchemeName + "," + AdminKeyAuthenticationHandler.SchemeName)]
[Route("api/best/tenants/{tenantId}/events")]
[ApiController]
public sealed class EventsController(IEventFeed feed, EventStreams streams, LiveTelemetry live, IDataReader reader, KeyUses keyUses, AppSettings settings, ILogger<EventsController> logger) : ControllerBase
{
    /// <summary>How often a quiet stream says it is alive, and the door checks the credential still opens the account.</summary>
    public static TimeSpan KeepAlive { get; set; } = TimeSpan.FromSeconds(15);

    private string? CallerNode => User.FindFirst("Node")?.Value;
    /// <summary>The node the credential belongs to, by its id: what a node-addressed event names.</summary>
    private string? CallerNodeId => User.FindFirst("NodeId")?.Value;
    /// <summary>The platform tenant's route is the admin lane: an administrator reads the admin feed there, and nothing else has events on it.</summary>
    private bool OnAdminLane => AdminLane.IsAdmin(User);

    [HttpGet("stream")]
    public async Task<IActionResult> Stream(string tenantId, [FromQuery] string? type, [FromQuery] string? correlationId, [FromQuery] string? source,
        [FromHeader(Name = "Last-Event-ID")] string? lastEventId, CancellationToken ct)
    {
        if (string.Equals(tenantId, settings.PlatformTenantId, StringComparison.OrdinalIgnoreCase) && !OnAdminLane) return NotFound(BestError.From("NOT_FOUND", "The platform has no events stream: open the stream of an account."));
        var person = CommandSenders.AccountOf(User) ?? "platform";
        var carried = OnAdminLane ? BestEvents.AdminTypes : BestEvents.Types;
        if (Types(type, carried) is var (types, wrong) && wrong is not null)
            return BadRequest(BestError.From("INVALID_PARAMETER", $"type: {wrong} is not an event this stream carries. The types are {string.Join(", ", carried)}; name one or several, comma-separated."));
        var wantedSource = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        long? after = null;
        if (!string.IsNullOrWhiteSpace(lastEventId))
        {
            if (!long.TryParse(lastEventId.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var offset) || offset == long.MaxValue)
                return BadRequest(BestError.From("INVALID_PARAMETER", "Last-Event-ID: send back the id of the last event this stream gave you (a number), or leave it out to start from now."));
            after = offset;
        }
        if (!feed.IsOn) return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", "The events stream is not available here yet: read with the queries."));
        // The slots are a credential's, not the account's: the person's page, their agent and each node hold their own; an administrator's are theirs, session and agent together.
        var credential = OnAdminLane ? $"admin:{AdminLane.AdminIdOf(User)}" : CallerNode is { } mine ? $"{person}/node:{mine}" : $"{person}/{User.FindFirst("AuthType")?.Value}";
        using var open = streams.TryOpen(credential);
        if (open is null)
            return StatusCode(StatusCodes.Status429TooManyRequests, BestError.From("TOO_MANY_STREAMS", $"At most {EventStreams.PerPerson} streams are open at once for one credential: close one, then open this again."));

        await using var subscription = await feed.OpenAsync(OnAdminLane ? AdminFeed.Tenant : tenantId, after, ct);
        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Accel-Buffering"] = "no";
        await Write($": listening on {tenantId}\n\n", ct);

        var correlation = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId.Trim();
        var node = CallerNodeId;
        var events = subscription.Events;
        // Telemetry beside the facts, never for a node's credential: the menu; on the admin lane every node's readings and every
        // order's inputs being fetched; on an account's its own orders' inputs being fetched and their devices' readings. It has
        // no id, so the place a reconnect resumes from stays the facts'; and no correlation, so a stream filtered to one has none.
        using var listener = node is null && correlation is null ? live.Listen(OnAdminLane, tenantId) : null;
        var telemetry = listener?.Envelopes;
        var last = after?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var due = DateTime.UtcNow + KeepAlive;
        Task<bool>? waiting = null;
        Task<bool>? hearing = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                waiting ??= events.WaitToReadAsync(ct).AsTask();
                if (telemetry is not null) hearing ??= telemetry.WaitToReadAsync(ct).AsTask();
                var left = due - DateTime.UtcNow;
                var first = left <= TimeSpan.Zero ? null : await Task.WhenAny(hearing is null ? [waiting, Task.Delay(left, ct)] : [waiting, hearing, Task.Delay(left, ct)]);
                if (first is not null && first == hearing)
                {
                    hearing = null;
                    if (!await first.ContinueWith(h => h.IsCompletedSuccessfully && ((Task<bool>)h).Result, TaskScheduler.Default))
                    {
                        telemetry = null;
                        continue;
                    }
                    while (DateTime.UtcNow < due && telemetry!.TryRead(out var envelope))
                    {
                        if (!BestEvents.Passes(envelope, types, null)) continue;
                        if (wantedSource is not null && !string.Equals(BestEvents.Text(envelope, "source"), wantedSource, StringComparison.Ordinal)) continue;
                        await Write($"data: {envelope.ToJsonString()}\n\n", ct);
                    }
                    continue;
                }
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
        if (string.Equals(tenantId, settings.PlatformTenantId, StringComparison.OrdinalIgnoreCase) && !OnAdminLane) return NotFound(BestError.From("NOT_FOUND", "The platform has no events: read an account's."));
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
        // The filters cut the log before the page does: the newest events that match, not the matches among the newest 200 of any kind.
        bool Matches(JsonObject envelope)
        {
            if (type is not null && !string.Equals(BestEvents.Text(envelope, "type"), type, StringComparison.Ordinal)) return false;
            if (correlationId is not null && !string.Equals(BestEvents.Text(envelope, "correlationid"), correlationId, StringComparison.OrdinalIgnoreCase)) return false;
            if (source is not null && !string.Equals(BestEvents.Text(envelope, "source"), source, StringComparison.Ordinal)) return false;
            if (node is not null ? !BestEvents.Concerns(envelope, node) : BestEvents.NodeOnly(envelope)) return false;
            if ((fromAt is not null || toAt is not null) && TryTime(BestEvents.Text(envelope, "time"), out var at) && at is { } when)
            {
                if (fromAt is { } f && when < f) return false;
                if (toAt is { } t && when > t) return false;
            }
            return true;
        }
        try
        {
            foreach (var told in await feed.NewestAsync(OnAdminLane ? AdminFeed.Tenant : tenantId, limit ?? 50, ct, Matches)) events.Add(told.Envelope.DeepClone());
        }
        catch (EventsNotReadException notRead)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, BestError.From("UNAVAILABLE", notRead.Message));
        }
        return Ok(new JsonObject { ["events"] = events });
    }

    /// <summary>Why the credential may no longer read this account's stream, or null while it may.</summary>
    private async Task<string?> ClosedAsync(string tenantId)
    {
        var authType = User.FindFirst("AuthType")?.Value;
        if (authType == AuthTypes.PlatformApiKey) return null;
        if (OnAdminLane) return await AdministratorClosedAsync(authType);
        // The account is a snapshot computed under the store's lock: never a live object read on this thread.
        var (read, account) = await reader.TryGetAccountAsync(tenantId);
        if (read && account is null or { ClosedAt: not null }) return "the account is closed";
        // On a workspace, the credential is its person's: they must still be in it, and a key must still open their own account.
        if (CommandSenders.AccountOf(User) is { } person && !string.Equals(person, tenantId, StringComparison.Ordinal))
        {
            var (inRead, role) = await WorkspaceAccess.RoleAsync(reader, person, tenantId);
            if (inRead && role is null) return "you are no longer in this workspace";
            if (read) (read, account) = await reader.TryGetAccountAsync(person);
        }
        var key = Request.Headers[AuthConstants.ApiKeyHeaderName].ToString();
        // Read on the detached snapshot. A stream held open is its key in use, so an agent that only listens does not read as idle.
        if (read && authType == AuthTypes.ApiKey && key.Length > 0)
        {
            var hash = AuthConstants.Sha256Hex(key);
            if (!account!.OpensWith(hash)) return "the key that opened this stream no longer opens the account";
            _ = keyUses.Note(CommandSenders.AccountOf(User) ?? tenantId, hash);
        }
        if (read && authType == AuthTypes.NodeKey && key.Length > 0 && account!.NodeOpenedBy(AuthConstants.Sha256Hex(key)) is null)
            return "the node's key that opened this stream was revoked or replaced";
        if (SignInEnded()) return "the sign-in that opened this stream has ended";
        if (authType == AuthTypes.BestToken && !BestAccessToken.TryValidate(BearerOrQueryToken(), settings.BestAuth.TokenSigningSecret, DateTimeOffset.UtcNow, out _))
            return "the access token that opened this stream has expired: exchange the key for a new one, and open it again with Last-Event-ID";
        return null;
    }

    /// <summary>Why an administrator's credential may no longer read the admin feed, or null while it may: their key is theirs still, their sign-in has not ended.</summary>
    private async Task<string?> AdministratorClosedAsync(string? authType)
    {
        if (SignInEnded()) return "the sign-in that opened this stream has ended";
        var key = Request.Headers[AuthConstants.ApiKeyHeaderName].ToString();
        if (authType == AuthTypes.AdminKey && key.Length > 0 && await reader.TryFindAdministratorByKeyHashAsync(AuthConstants.Sha256Hex(key)) is (true, null))
            return "the admin key that opened this stream was revoked or replaced";
        return null;
    }

    private bool SignInEnded() =>
        User.FindFirst("exp")?.Value is { } exp && long.TryParse(exp, out var seconds) && DateTimeOffset.FromUnixTimeSeconds(seconds) < DateTimeOffset.UtcNow;

    private string BearerOrQueryToken()
    {
        var authorization = Request.Headers.Authorization.ToString();
        return authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization["Bearer ".Length..].Trim() : Request.Query["access_token"].ToString();
    }

    private static (IReadOnlySet<string>? Types, string? Wrong) Types(string? type, string[] carried)
    {
        if (string.IsNullOrWhiteSpace(type)) return (null, null);
        var asked = type.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var wrong = asked.FirstOrDefault(t => !carried.Contains(t, StringComparer.Ordinal));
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

/// <summary>How many events streams a credential holds open on this host: a few, never one per stray reconnect. The public
/// surface's, which no credential opens, are counted by the address that opened them and all together on the host.</summary>
public sealed class EventStreams
{
    public const int PerPerson = 4;
    public const int PublicPerAddress = 8;
    public const int PublicOnHost = 2000;
    public const string Public = "public";
    private readonly ConcurrentDictionary<string, int> _open = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Who opened a public stream, for its bound: an IPv4 address whole, an IPv6 one by its /64, the least a host is given,
    /// so one host cannot take the host's streams by minting addresses.</summary>
    public static string AddressOf(System.Net.IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return $"{new System.Net.IPAddress(bytes)}/64";
    }

    public IDisposable? TryOpen(string person, int most = PerPerson)
    {
        var now = _open.AddOrUpdate(person, 1, (_, n) => n + 1);
        if (now <= most) return new Place(this, person);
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
