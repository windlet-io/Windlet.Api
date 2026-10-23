using System.Net;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Contracts.Model.Composing;

namespace Services;

/// <summary>Where a production's video link stands right now, and what it plays.</summary>
public sealed record VideoShareState(string Status, string? EndedReason, ProductionDto? Production, ProjectDto? Project, AssetDto? Render);

/// <summary>
/// A production's video link (2026-10-01): ONE rule decides whether it plays — the public page and the owner's list read it
/// here, so what the owner is told is what a viewer gets. The link plays the production's NEWEST ready render, read on every
/// request: nothing is stored about which render that is, so rendering again updates every place the link is shared.
/// </summary>
public static class VideoShares
{
    /// <summary>Every refusal on the public surface, whatever its reason: the surface confirms nothing about which links exist.</summary>
    public const string Refusal = "This video is no longer available.";
    public const string EndedArchived = "archived";
    public const string EndedNoRender = "no-render";
    /// <summary>The Renderer's own cuts (Renders.Width/Height there): what a render that was never measured is shown at.</summary>
    public const int DefaultWidth = 1280;
    public const int DefaultHeight = 720;

    /// <summary>
    /// live — the production and its project are active and it has a ready render to play; revoked — the owner stopped it;
    /// ended — the production or the project was archived (archived), or nothing ready is left to play (no-render). Null when
    /// the store did not answer: the caller says so rather than guessing.
    /// </summary>
    public static async Task<VideoShareState?> StateAsync(ShareDto share, IDataReader reader)
    {
        if (share.IsRevoked) return new VideoShareState(ShareStatus.Revoked, null, null, null, null);
        if (string.IsNullOrWhiteSpace(share.ProductionId)) return new VideoShareState(ShareStatus.Ended, EndedNoRender, null, null, null);
        var (okProduction, production) = await reader.TryGetProductionAsync(share.TenantId, share.ProductionId);
        if (!okProduction) return null;
        var (okProject, project) = await reader.TryGetProjectAsync(share.TenantId, production?.ProjectId ?? share.ProjectId);
        if (!okProject) return null;
        if (production is null || string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase) || project is null || !project.IsActive)
            return new VideoShareState(ShareStatus.Ended, EndedArchived, production, project, null);
        var (okRender, render) = await reader.TryGetNewestRenderAsync(share.TenantId, share.ProductionId);
        if (!okRender) return null;
        return render is null
            ? new VideoShareState(ShareStatus.Ended, EndedNoRender, production, project, null)
            : new VideoShareState(ShareStatus.Live, null, production, project, render);
    }

    public static string Link(string siteUrl, string key) => $"{siteUrl.TrimEnd('/')}/v/{key}";
    public static string EmbedUrl(string siteUrl, string key) => $"{Link(siteUrl, key)}/embed";
    public static string VideoUrl(string siteUrl, string key) => $"{Link(siteUrl, key)}/video.mp4";

    /// <summary>The iframe a web page pastes: sized from the render, full width, its title the production's name (DATA, escaped).</summary>
    public static string EmbedHtml(string embedUrl, string title, int? width, int? height)
    {
        var w = width is > 0 ? width.Value : DefaultWidth;
        var h = height is > 0 ? height.Value : DefaultHeight;
        var shownHeight = (int)Math.Round(640.0 * h / w);
        return $"<iframe src=\"{WebUtility.HtmlEncode(embedUrl)}\" title=\"{WebUtility.HtmlEncode(title)}\" width=\"640\" height=\"{shownHeight}\" " +
               $"style=\"border:0;width:100%;height:auto;aspect-ratio:{w}/{h}\" allow=\"picture-in-picture\" allowfullscreen loading=\"lazy\"></iframe>";
    }
}

/// <summary>What a video link's page shows: the production's name and the newest render's facts, with short-lived signed URLs. No id of any kind.</summary>
/// <param name="PosterAtMs">The moment the poster shows (2026-10-16): it changes when the person chooses another, so a page can tell a new poster from the old one.</param>
public sealed record PublicVideo(string Title, int? DurationSeconds, int Width, int Height, string? Language, string VideoUrl, string? PosterUrl, string? CaptionsUrl, string? LogoUrl, int? PosterAtMs = null);

/// <summary>
/// Turning a video link's key into what it plays — the check the public page makes on every request (2026-10-01), in the
/// <see cref="GuestGrantResolver"/> shape: the signature proves the link was minted here; the ShareLink leads to the share;
/// the Share, the production, the project and the newest render decide (<see cref="VideoShares.StateAsync"/>). Every
/// refusal is the same answer to the caller; which one it was belongs in the log, with the link id only.
/// </summary>
public static class PublicVideoResolver
{
    public sealed record Outcome(PublicVideo? Video, string? LogReason, bool StoreUnavailable = false)
    {
        public static Outcome No(string reason, bool storeUnavailable = false) => new(null, reason, storeUnavailable);
    }

    public static async Task<Outcome> ResolveAsync(string? key, AppSettings settings, IDataReader reader, IAssetUrlMinter urls, DateTime nowUtc)
    {
        if (!settings.SharingEnabled) return Outcome.No("sharing is off");
        if (!VideoLink.TryParse(key, settings.SharingSigningSecret, out var linkId)) return Outcome.No("not a key minted here");

        var (okLink, link) = await reader.TryGetShareLinkAsync(linkId);
        if (!okLink) return Outcome.No($"the link store could not be read ({linkId})", storeUnavailable: true);
        if (link is null) return Outcome.No($"no link {linkId}");

        var (okShare, share) = await reader.TryGetShareAsync(link.TenantId, link.ShareId);
        if (!okShare) return Outcome.No($"the share store could not be read ({linkId})", storeUnavailable: true);
        if (share is null || !share.IsProduction || !string.Equals(share.LinkId, linkId, StringComparison.Ordinal))
            return Outcome.No($"link {linkId} leads to no video share");

        var state = await VideoShares.StateAsync(share, reader);
        if (state is null) return Outcome.No($"the studio's documents could not be read ({linkId})", storeUnavailable: true);
        if (state.Status != ShareStatus.Live || state.Render is not { } render || state.Production is not { } production)
            return Outcome.No($"link {linkId} is {state.Status}{(state.EndedReason is null ? "" : $" ({state.EndedReason})")}");

        var lifetime = TimeSpan.FromMinutes(Math.Max(1, settings.Sharing.VideoUrlTtlMinutes));
        var video = urls.MintGet(render.StorageKey, nowUtc, null, lifetime);
        if (video is null) return Outcome.No($"no storage link can be minted on this host ({linkId})", storeUnavailable: true);
        var poster = string.IsNullOrWhiteSpace(render.PosterStorageKey) ? null : urls.MintGet(render.PosterStorageKey, nowUtc, null, lifetime);
        var captions = render.CaptionsBytes is > 0 ? urls.MintGet(render.StorageKey + ".srt", nowUtc, null, lifetime) : null;
        string? logo = null;
        if (state.Project?.LogoAssetId is { Length: > 0 } logoId)
        {
            var (okLogo, asset) = await reader.TryGetAssetAsync(share.TenantId, logoId);
            if (okLogo && asset is { PurgedAt: null } && string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase))
                logo = urls.MintGet(asset.StorageKey, nowUtc, null, lifetime)?.Url;
        }

        return new Outcome(new PublicVideo(
            string.IsNullOrWhiteSpace(production.Name) ? "A video made with Sudio" : production.Name,
            render.DurationSeconds,
            render.Width is > 0 ? render.Width.Value : VideoShares.DefaultWidth,
            render.Height is > 0 ? render.Height.Value : VideoShares.DefaultHeight,
            production.Language ?? render.Language,
            video.Value.Url, poster?.Url, captions?.Url, logo, poster is null ? null : render.PosterAtMs), null);
    }
}
