using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Windlet.Api.Auth;
using Windlet.Services;
using Windlet.Services.Console;
using Windlet.Services.Platform;

namespace Windlet.Api.Controllers;

/// <summary>
/// The Console's one door: the page POSTs a turn and reads the answer as server-sent events while it happens. A person's session
/// alone opens it, and goes on to the BEST surface unchanged, so the Console acts as them and nobody else.
/// </summary>
[Authorize(AuthenticationSchemes = SessionAuthentication.SchemeName)]
[ApiController]
[Route("api/console/tenants/{tenantId}")]
public sealed class ConsoleController(WindletConsole console) : ControllerBase
{
    /// <summary>Whether a path is the turn (api/console/tenants/{tenantId}/turns), matched the way routing matches it: the request
    /// log never keeps that body (the conversation) and passes the event stream through.</summary>
    public static bool IsTurn(PathString path) =>
        path.StartsWithSegments("/api/console/tenants", StringComparison.OrdinalIgnoreCase, out var rest)
        && rest.Value?.TrimEnd('/').Split('/') is ["", { Length: > 0 }, var turns]
        && turns.Equals("turns", StringComparison.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>POST api/console/tenants/{tenantId}/turns: one turn, answered as <c>text/event-stream</c>.</summary>
    [HttpPost("turns")]
    [EnableRateLimiting("write")]
    [RequestSizeLimit(2_000_000)]
    public async Task Turn(string tenantId, [FromBody] ConsoleTurn turn, CancellationToken ct)
    {
        // The key and the allowance are the signed-in person's own, never those of the account the route names.
        var person = CommandSenders.AccountOf(User);
        if (person is null)
        {
            Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        ConsoleModel? model;
        try
        {
            model = await console.ModelForAsync(person);
        }
        catch (PlatformUnavailableException)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Response.WriteAsJsonAsync(new { error = "The Console can't be reached just now. Try again in a moment." }, ct);
            return;
        }
        if (model is null)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Response.WriteAsJsonAsync(new { error = "The Console is off on this host." }, ct);
            return;
        }

        var authorization = Request.Headers.Authorization.ToString();
        var session = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : string.Empty;

        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-store";
        // The ingress must pass every event on as it is written, not hold the stream back until it ends.
        Response.Headers["X-Accel-Buffering"] = "no";
        await Response.Body.FlushAsync(ct);

        var channel = Channel.CreateUnbounded<ConsoleEvent>(new UnboundedChannelOptions { SingleReader = true });
        var run = console.RunAsync(tenantId, person, session, turn, model, channel.Writer, ct);
        var reader = channel.Reader;
        var ready = reader.WaitToReadAsync(ct).AsTask();
        while (true)
        {
            // A comment line every 15 seconds: a proxy closes a stream that says nothing, and a tool call can take a while.
            if (await Task.WhenAny(ready, Task.Delay(TimeSpan.FromSeconds(15), ct)) != ready)
            {
                await WriteAsync(": working\n\n", ct);
                continue;
            }
            if (!await ready) break;
            while (reader.TryRead(out var e))
                await WriteAsync($"event: {e.Name}\ndata: {JsonSerializer.Serialize(e.Data, Json)}\n\n", ct);
            ready = reader.WaitToReadAsync(ct).AsTask();
        }
        await run;
    }

    private async Task WriteAsync(string text, CancellationToken ct)
    {
        await Response.WriteAsync(text, ct);
        await Response.Body.FlushAsync(ct);
    }
}
