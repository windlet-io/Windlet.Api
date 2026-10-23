using Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Services;

namespace Api.Controllers;

/// <summary>
/// The studio's status (2026-10-21, Sudio.Docs#132): what the site's public /status page reads. Anonymous by design and says
/// nothing of any account: each part's state from the work in flight across the studio (<see cref="StatusReport"/>). ONE read
/// serves every caller for 30 seconds, and callers that arrive while it runs wait for that same read (a slow store is when
/// people open a status page), so the store sees one aggregation at a time. Per-viewer limited like the other public reads.
/// Route: /api/synion/status. No POST.
/// </summary>
[AllowAnonymous]
[EnableRateLimiting("public-status")]
[Route("api/synion/status")]
[ApiController]
public class StatusController(IDataReader dataReader) : ControllerBase
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);
    private static readonly object Gate = new();
    /// <summary>The read in flight or last made, with when it began: one reference, swapped whole, so a reader never sees half of it.</summary>
    private static Kept? _kept;

    private sealed record Kept(DateTime At, Task<object> Read);

    [HttpGet]
    public async Task<IActionResult> Get()
    {
        Response.Headers.CacheControl = "no-store";
        var now = DateTime.UtcNow;
        Kept kept;
        lock (Gate)
        {
            // A read still running is awaited however long it takes (one aggregation at a time); a finished one serves for 30 seconds.
            kept = _kept is { } k && (!k.Read.IsCompleted || (now - k.At < Fresh && !k.Read.IsFaulted)) ? k : (_kept = new Kept(now, ReadAsync(dataReader, now)));
        }
        return Ok(await kept.Read);
    }

    private static async Task<object> ReadAsync(IDataReader reader, DateTime now)
    {
        var (read, work) = await reader.TryGetWorkInFlightAsync(now - StatusReport.Window, now.AddHours(-1));
        var (studio, says, parts) = StatusReport.Build(read, work, now);
        return new { checkedAt = now, studio = new { state = studio, says }, parts = parts.Select(p => new { id = p.Id, name = p.Name, state = p.State, says = p.Says }) };
    }
}
