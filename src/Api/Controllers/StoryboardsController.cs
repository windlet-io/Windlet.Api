using Contracts;
using Contracts.Model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Services;

namespace Api.Controllers;

/// <summary>
/// A production's storyboard by link (2026-10-04): what the site's /b/{key} pages read. Anonymous by design — the KEY is the
/// check (<see cref="PublicStoryboardResolver"/>): a signature minted here for a storyboard, a live share of that kind, an active
/// production and project, a ready storyboard. It answers the board's title, the production's name, whether it was imagined
/// and every drawn panel with its words, a signed picture URL and the page it was drawn from; and, since 2026-10-08, what was made
/// from the board as far as it exists: its keyframes (signed pictures), the production's newest film (its shot clips, signed
/// videos, with their words) and its newest cut of a film (a signed video, poster and subtitles). Nothing else: no id of any kind.
/// Every refusal is the same 404; a store that does not answer is a 503. Route base: /api/synion/storyboards. No POST.
/// </summary>
[AllowAnonymous]
[EnableRateLimiting("public-storyboard")]
[Route("api/synion/storyboards")]
[ApiController]
public class StoryboardsController(IDataReader dataReader, IAssetUrlMinter urls, AppSettings settings, ILogger<StoryboardsController> logger) : ControllerBase
{
    [HttpGet("{key}")]
    public async Task<IActionResult> Get(string key)
    {
        Response.Headers.CacheControl = "no-store";
        var outcome = await PublicStoryboardResolver.ResolveAsync(key, settings, dataReader, urls, DateTime.UtcNow);
        if (outcome.Storyboard is { } b)
            return Ok(new
            {
                title = b.Title,
                productionName = b.ProductionName,
                language = b.Language,
                logoUrl = b.LogoUrl,
                imagined = b.Imagined,
                panels = b.Panels.Select(p => new { index = p.Index, shows = p.Shows, words = p.Words, camera = p.Camera, timing = p.Timing, continuity = p.Continuity, imageUrl = p.ImageUrl, width = p.Width, height = p.Height, pageUrl = p.PageUrl, pageTitle = p.PageTitle }).ToArray(),
                // What was made from the board (2026-10-08): its keyframes, the film and its cut, each as far as it exists.
                keyframes = b.Keyframes.Select(p => new { index = p.Index, shows = p.Shows, words = p.Words, camera = p.Camera, timing = p.Timing, imageUrl = p.ImageUrl, width = p.Width, height = p.Height }).ToArray(),
                film = b.Film is { } f ? new { title = f.Title, clips = f.Clips.Select(c => new { index = c.Index, shows = c.Shows, words = c.Words, camera = c.Camera, videoUrl = c.VideoUrl, width = c.Width, height = c.Height, durationMs = c.DurationMs }).ToArray() } : null,
                cut = b.Cut is { } c ? new { videoUrl = c.VideoUrl, posterUrl = c.PosterUrl, captionsUrl = c.CaptionsUrl, durationSeconds = c.DurationSeconds, width = c.Width, height = c.Height } : null
            });
        logger.LogInformation("Storyboard link refused: {Reason}", outcome.LogReason);
        return outcome.StoreUnavailable
            ? StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "This storyboard can't be shown right now." })
            : NotFound(new { error = StoryboardShares.Refusal });
    }
}
