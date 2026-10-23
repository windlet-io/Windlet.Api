using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Services.Assistant;

namespace Api.Controllers;

/// <summary>
/// The studio assistant's one door (2026-09-25): the page POSTs a turn and reads the answer as server-sent events while it
/// happens. The person's own credential (their Hanko session from the page, or the account's key) goes on to the BaaS
/// unchanged, so the assistant acts as them and nobody else.
/// </summary>
[Authorize]
[ApiController]
[Route("api/synion/tenants/{tenantId}/assistant")]
public sealed class AssistantController(StudioAssistant assistant) : ControllerBase
{
    /// <summary>Whether a path is this controller's turn endpoint (api/synion/tenants/{tenantId}/assistant/turns), matched the
    /// way routing matches it: the request log passes that event stream straight through, and nothing else.</summary>
    public static bool IsTurn(PathString path) =>
        path.StartsWithSegments("/api/synion/tenants", StringComparison.OrdinalIgnoreCase, out var rest)
        && rest.Value?.TrimEnd('/').Split('/') is ["", { Length: > 0 }, var assistant, var turns]
        && assistant.Equals("assistant", StringComparison.OrdinalIgnoreCase)
        && turns.Equals("turns", StringComparison.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>POST api/synion/tenants/{tenantId}/assistant/turns: one turn, answered as <c>text/event-stream</c>.</summary>
    [HttpPost("turns")]
    [RequestSizeLimit(2_000_000)]
    public async Task Turn(string tenantId, [FromBody] AssistantTurn turn, CancellationToken ct)
    {
        if (!assistant.IsOn)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Response.WriteAsJsonAsync(new { error = "The assistant is not switched on here yet." }, ct);
            return;
        }

        var authorization = Request.Headers.Authorization.ToString();
        var credential = new AssistantCredential(
            authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : null,
            Request.Headers["X-Api-Key"].FirstOrDefault(),
            Services.WorkspaceAccess.PersonOf(User));

        Response.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-store";
        // The ingress must pass every event on as it is written, not hold the stream back until it ends.
        Response.Headers["X-Accel-Buffering"] = "no";
        await Response.Body.FlushAsync(ct);

        var channel = Channel.CreateUnbounded<AssistantEvent>(new UnboundedChannelOptions { SingleReader = true });
        var run = assistant.RunAsync(tenantId, credential, turn, channel.Writer, ct);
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
