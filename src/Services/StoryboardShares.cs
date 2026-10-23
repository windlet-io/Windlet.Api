using System.Net;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Contracts.Model.Composing;

namespace Services;

/// <summary>Where a production's storyboard link stands right now, and what it shows.</summary>
public sealed record StoryboardShareState(string Status, string? EndedReason, ProductionDto? Production, ProjectDto? Project, AssetDto? Storyboard);

/// <summary>
/// A production's storyboard link (2026-10-04): ONE rule decides whether it shows — the public page and the owner's list read
/// it here, so what the owner is told is what a viewer gets. The link shows the production's NEWEST ready storyboard, read on
/// every request, as a video link plays the newest ready render: designing the board again updates every place it went. It
/// cannot ride on the video link: a storyboard exists before any render, and a video link without a render has ended.
/// </summary>
public static class StoryboardShares
{
    /// <summary>Every refusal on the public surface, whatever its reason: the surface confirms nothing about which links exist.</summary>
    public const string Refusal = "This storyboard is no longer available.";
    public const string EndedArchived = "archived";
    public const string EndedNoStoryboard = "no-storyboard";

    /// <summary>
    /// live — the production and its project are active and it has a ready storyboard to show; revoked — the owner stopped
    /// it; ended — the production or the project was archived (archived), or no ready storyboard is left (no-storyboard).
    /// Null when the store did not answer: the caller says so rather than guessing.
    /// </summary>
    public static async Task<StoryboardShareState?> StateAsync(ShareDto share, IDataReader reader)
    {
        if (share.IsRevoked) return new StoryboardShareState(ShareStatus.Revoked, null, null, null, null);
        if (string.IsNullOrWhiteSpace(share.ProductionId)) return new StoryboardShareState(ShareStatus.Ended, EndedNoStoryboard, null, null, null);
        var (okProduction, production) = await reader.TryGetProductionAsync(share.TenantId, share.ProductionId);
        if (!okProduction) return null;
        var (okProject, project) = await reader.TryGetProjectAsync(share.TenantId, production?.ProjectId ?? share.ProjectId);
        if (!okProject) return null;
        if (production is null || string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase) || project is null || !project.IsActive)
            return new StoryboardShareState(ShareStatus.Ended, EndedArchived, production, project, null);
        var (okBoard, board) = await reader.TryGetNewestStoryboardAsync(share.TenantId, share.ProductionId);
        if (!okBoard) return null;
        return board is null
            ? new StoryboardShareState(ShareStatus.Ended, EndedNoStoryboard, production, project, null)
            : new StoryboardShareState(ShareStatus.Live, null, production, project, board);
    }

    public static string Link(string siteUrl, string key) => $"{siteUrl.TrimEnd('/')}/b/{key}";
    public static string EmbedUrl(string siteUrl, string key) => $"{Link(siteUrl, key)}/embed";

    /// <summary>The iframe a web page pastes: full width, the panels' own 3:2 frame, its title the storyboard's (DATA, escaped).</summary>
    public static string EmbedHtml(string embedUrl, string title) =>
        $"<iframe src=\"{WebUtility.HtmlEncode(embedUrl)}\" title=\"{WebUtility.HtmlEncode(title)}\" width=\"640\" height=\"427\" " +
        $"style=\"border:0;width:100%;height:auto;aspect-ratio:{Storyboards.DefaultWidth}/{Storyboards.DefaultHeight}\" loading=\"lazy\"></iframe>";

    /// <summary>The storyboard's title as people read it: its own, else the asset's name, else a plain one.</summary>
    public static string TitleOf(AssetDto? board) =>
        board?.Storyboard?.Title is { Length: > 0 } title ? title
        : board?.Name is { Length: > 0 } name ? name
        : "A storyboard made with Sudio";
}

/// <summary>
/// What a storyboard link's page shows: the board's title, the production's name, whether it was drawn from a description
/// (Imagined) and every READY panel with its words, a short-lived picture URL and, when it was drawn from a page, where that
/// page is — its title and its address without query or fragment (<see cref="Storyboards.PublicPageUrl"/>). Since 2026-10-08 (the
/// owner: the link shows the whole production, not the plan alone), also what was made from the board: its keyframes, the film
/// shot from them and its cut, each as far as it exists. No id of any kind.
/// </summary>
public sealed record PublicStoryboard(string Title, string ProductionName, string? Language, string? LogoUrl, bool Imagined, IReadOnlyList<PublicStoryboardPanel> Panels,
    IReadOnlyList<PublicStoryboardPanel> Keyframes, PublicFilm? Film, PublicCut? Cut);

/// <summary>The production's newest film, its shot clips in order, each with its panel's words and a short-lived video URL.</summary>
public sealed record PublicFilm(string Title, IReadOnlyList<PublicFilmClip> Clips);

public sealed record PublicFilmClip(int Index, string Shows, string? Words, string? Camera, string VideoUrl, int Width, int Height, long? DurationMs);

/// <summary>The production's newest ready cut of a film: the video, its poster and its subtitle track, each a short-lived URL.</summary>
public sealed record PublicCut(string VideoUrl, string? PosterUrl, string? CaptionsUrl, int? DurationSeconds, int Width, int Height);

public sealed record PublicStoryboardPanel(int Index, string Shows, string? Words, string? Camera, string? Timing, string ImageUrl, int Width, int Height, string? PageUrl, string? PageTitle,
    string? Continuity = null);

/// <summary>
/// Turning a storyboard link's key into what it shows — the check the public page makes on every request (2026-10-04), in the
/// <see cref="PublicVideoResolver"/> shape: the signature proves the link was minted here, for a storyboard; the ShareLink leads
/// to the share; the Share (of the storyboard kind, with this link id), the production, the project and the newest ready
/// storyboard decide (<see cref="StoryboardShares.StateAsync"/>). Every refusal is the same answer to the caller; which one it
/// was belongs in the log, with the link id only.
/// </summary>
public static class PublicStoryboardResolver
{
    public sealed record Outcome(PublicStoryboard? Storyboard, string? LogReason, bool StoreUnavailable = false)
    {
        public static Outcome No(string reason, bool storeUnavailable = false) => new(null, reason, storeUnavailable);
    }

    public static async Task<Outcome> ResolveAsync(string? key, AppSettings settings, IDataReader reader, IAssetUrlMinter urls, DateTime nowUtc)
    {
        if (!settings.SharingEnabled) return Outcome.No("sharing is off");
        if (!StoryboardLink.TryParse(key, settings.SharingSigningSecret, out var linkId)) return Outcome.No("not a storyboard key minted here");

        var (okLink, link) = await reader.TryGetShareLinkAsync(linkId);
        if (!okLink) return Outcome.No($"the link store could not be read ({linkId})", storeUnavailable: true);
        if (link is null) return Outcome.No($"no link {linkId}");

        var (okShare, share) = await reader.TryGetShareAsync(link.TenantId, link.ShareId);
        if (!okShare) return Outcome.No($"the share store could not be read ({linkId})", storeUnavailable: true);
        if (share is null || !share.IsStoryboard || !string.Equals(share.LinkId, linkId, StringComparison.Ordinal))
            return Outcome.No($"link {linkId} leads to no storyboard share");

        var state = await StoryboardShares.StateAsync(share, reader);
        if (state is null) return Outcome.No($"the studio's documents could not be read ({linkId})", storeUnavailable: true);
        if (state.Status != ShareStatus.Live || state.Storyboard is not { } board || state.Production is not { } production)
            return Outcome.No($"link {linkId} is {state.Status}{(state.EndedReason is null ? "" : $" ({state.EndedReason})")}");

        var lifetime = TimeSpan.FromMinutes(Math.Max(1, settings.Sharing.VideoUrlTtlMinutes));
        var panels = new List<PublicStoryboardPanel>();
        foreach (var p in Storyboards.Stored(board))
        {
            var picture = urls.MintGet(p.StorageKey!, nowUtc, null, lifetime);
            if (picture is null) return Outcome.No($"no storage link can be minted on this host ({linkId})", storeUnavailable: true);
            panels.Add(new PublicStoryboardPanel(p.Index, p.Shows, p.Words, p.Camera, p.Timing, picture.Value.Url,
                p.Width is > 0 ? p.Width.Value : Storyboards.DefaultWidth, p.Height is > 0 ? p.Height.Value : Storyboards.DefaultHeight,
                Storyboards.PublicPageUrl(p.PageUrl), string.IsNullOrWhiteSpace(p.PageTitle) ? null : p.PageTitle, p.Continuity));
        }
        if (panels.Count == 0) return Outcome.No($"link {linkId}'s storyboard has no drawn panel");

        string? logo = null;
        if (state.Project?.LogoAssetId is { Length: > 0 } logoId)
        {
            var (okLogo, asset) = await reader.TryGetAssetAsync(share.TenantId, logoId);
            if (okLogo && asset is { PurgedAt: null } && string.Equals(asset.Status, "ready", StringComparison.OrdinalIgnoreCase))
                logo = urls.MintGet(asset.StorageKey, nowUtc, null, lifetime)?.Url;
        }

        var (keyframes, film, cut) = await MadeFromAsync(share.TenantId, production, board, reader, urls, nowUtc, lifetime);
        return new Outcome(new PublicStoryboard(
            StoryboardShares.TitleOf(board),
            string.IsNullOrWhiteSpace(production.Name) ? "A production made with Sudio" : production.Name,
            production.Language,
            logo,
            board.Storyboard?.Imagined == true,
            panels, keyframes, film, cut), null);
    }

    /// <summary>
    /// What was made from the board, as far as it exists (2026-10-08): the newest ready keyframes made FROM it, the production's newest
    /// film with a clip shot, and its newest ready cut of a film. A part the store did not answer for, or whose file cannot be signed,
    /// is left out: the board still shows.
    /// </summary>
    private static async Task<(IReadOnlyList<PublicStoryboardPanel> Keyframes, PublicFilm? Film, PublicCut? Cut)> MadeFromAsync(string tenantId, ProductionDto production, AssetDto board,
        IDataReader reader, IAssetUrlMinter urls, DateTime nowUtc, TimeSpan lifetime)
    {
        bool FromThis(AssetDto b) => Storyboards.IsKeyframes(b) && b.PurgedAt is null && string.Equals(b.Status, "ready", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(b.Storyboard?.DerivedFrom, board.CorrelationId, StringComparison.OrdinalIgnoreCase) || string.Equals(Storyboards.IdOf(b.SourceAssetId), board.CorrelationId, StringComparison.OrdinalIgnoreCase));
        var keyframes = new List<PublicStoryboardPanel>();
        var (okBoards, boards) = await Storyboards.BoardsAsync(reader, tenantId, production.ProjectId, production.Id, seen => seen.Any(FromThis));
        if (okBoards && boards.FirstOrDefault(FromThis) is { } made)
            foreach (var p in Storyboards.Stored(made))
                if (urls.MintGet(p.StorageKey!, nowUtc, null, lifetime) is { } picture)
                    keyframes.Add(new PublicStoryboardPanel(p.Index, p.Shows, p.Words, p.Camera, p.Timing, picture.Url,
                        p.Width is > 0 ? p.Width.Value : Storyboards.DefaultWidth, p.Height is > 0 ? p.Height.Value : Storyboards.DefaultHeight, null, null));

        PublicFilm? film = null;
        var films = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, production.Id, Films.Kind, null, 1, null, null, null);
        if (films.Success && films.Assets.FirstOrDefault(f => f.PurgedAt is null) is { Film: { } facts } newest)
        {
            var clips = new List<PublicFilmClip>();
            foreach (var c in facts.Clips.Where(c => c is { IsReady: true, StorageKey.Length: > 0 }).OrderBy(c => c.Index))
                if (urls.MintGet(c.StorageKey!, nowUtc, null, lifetime) is { } video)
                    clips.Add(new PublicFilmClip(c.Index, c.Shows, c.Words, c.Camera, video.Url, c.Width is > 0 ? c.Width.Value : VideoShares.DefaultWidth, c.Height is > 0 ? c.Height.Value : VideoShares.DefaultHeight, c.DurationMs));
            if (clips.Count > 0) film = new PublicFilm(string.IsNullOrWhiteSpace(facts.Title) ? StoryboardShares.TitleOf(board) : facts.Title, clips);
        }

        PublicCut? cut = null;
        // The newest cut of a film, read page by page past any recording's renders (Copilot's review of Synion.Api#78).
        AssetDto? render = null;
        string? cursor = null;
        do
        {
            var page = await reader.TryGetAssetsAsync(tenantId, production.ProjectId, production.Id, "render", "ready", 20, cursor, null, null);
            if (!page.Success) break;
            render = page.Assets.FirstOrDefault(r => r.PurgedAt is null && (r.ExpiresAt is null || r.ExpiresAt > nowUtc) && Films.IsCut(r) && !string.IsNullOrWhiteSpace(r.StorageKey));
            cursor = page.NextCursor;
        } while (render is null && cursor is not null);
        if (render is not null && urls.MintGet(render.StorageKey, nowUtc, null, lifetime) is { } file)
        {
            var poster = string.IsNullOrWhiteSpace(render.PosterStorageKey) ? null : urls.MintGet(render.PosterStorageKey, nowUtc, null, lifetime);
            var captions = render.CaptionsBytes is > 0 ? urls.MintGet(render.StorageKey + ".srt", nowUtc, null, lifetime) : null;
            cut = new PublicCut(file.Url, poster?.Url, captions?.Url, render.DurationSeconds,
                render.Width is > 0 ? render.Width.Value : VideoShares.DefaultWidth, render.Height is > 0 ? render.Height.Value : VideoShares.DefaultHeight);
        }
        return (keyframes, film, cut);
    }
}
