using Contracts;
using Contracts.Model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Services;

namespace Api.Controllers;

/// <summary>
/// A production's video by link (2026-10-01): what the site's /v/{key} pages read. Anonymous by
/// design — the KEY is the check (<see cref="PublicVideoResolver"/>): a signature minted here, a live share, an active
/// production and project, a ready render. It answers the production's name and the newest render's facts with signed URLs,
/// and nothing else: no id of any kind. Every refusal is the same 404; a store that does not answer is a 503. Route base:
/// /api/synion/videos. No POST.
/// </summary>
[AllowAnonymous]
[EnableRateLimiting("public-video")]
[Route("api/synion/videos")]
[ApiController]
public class VideosController(IDataReader dataReader, IAssetUrlMinter urls, AppSettings settings, ILogger<VideosController> logger) : ControllerBase
{
    [HttpGet("{key}")]
    public async Task<IActionResult> Get(string key)
    {
        Response.Headers.CacheControl = "no-store";
        var outcome = await PublicVideoResolver.ResolveAsync(key, settings, dataReader, urls, DateTime.UtcNow);
        if (outcome.Video is { } v)
            return Ok(new { title = v.Title, durationSeconds = v.DurationSeconds, width = v.Width, height = v.Height, language = v.Language, videoUrl = v.VideoUrl, posterUrl = v.PosterUrl, captionsUrl = v.CaptionsUrl, logoUrl = v.LogoUrl, posterAtMs = v.PosterAtMs });
        logger.LogInformation("Video link refused: {Reason}", outcome.LogReason);
        return outcome.StoreUnavailable
            ? StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "This video can't be shown right now." })
            : NotFound(new { error = VideoShares.Refusal });
    }
}
