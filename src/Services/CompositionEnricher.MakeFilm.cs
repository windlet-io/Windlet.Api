using System.Text.Json.Nodes;
using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Composing;

namespace Services;

/// <summary>
/// FROM A PROMPT TO A FILM (2026-10-22, Sudio.Docs#92): the film of an imagined board, carried on by the film lane (<see cref="FilmFlows"/>):
/// its keyframes, the film shot from them on the studio's GPU, and its cut. Asked for once, at the board's design (design-storyboard Film) or
/// on its ready board (make-film): asking is the consent, and nothing waits on the person after it. Everything the lane's steps would be
/// refused for that can be known now is refused now, by the same names.
/// </summary>
public static partial class CompositionEnricher
{
    public const string MakeFilmSchema = "make-film";

    /// <summary>The film's own limits, read before anything is drawn or shot: the account's films a day and the seconds a film may last.</summary>
    private static async Task<string?> CheckFilmLimitsAsync(IEnumerable<string?> timings, string tenantId, IDataReader reader, AppSettings? settings, Contracts.Model.Accounting.UserProfile? account)
    {
        var perDay = FeatureSettings.ValueOf(settings, account, FeatureSettings.Films, FeatureSettings.FilmsPerDay);
        var (okCount, started) = await reader.TryCountFilmsAsync(tenantId, DateTime.UtcNow.AddDays(-1));
        if (!okCount) return "The asset store could not be read; try again.";
        if (started >= perDay)
            return $"DAILY_LIMIT: this account has started {started} films in the last 24 hours, and its films filmsPerDay setting allows {perDay}.{await FreesUpAsync(reader, tenantId, "film", started, perDay, 1)} Ask for the film then — or, when the person asks for more, set-feature-setting with Feature films, Name filmsPerDay.";
        var seconds = timings.Sum(Films.SecondsOf);
        var most = FeatureSettings.ValueOf(settings, account, FeatureSettings.Films, FeatureSettings.SecondsPerFilm);
        if (seconds > most)
            return $"FILM_TOO_LONG: this film would shoot {seconds:0.#} seconds (one clip per panel, each as long as its panel's timing says), and the account's films secondsPerFilm setting allows {most}. Shorten the panels' timing, or, when the person asks for longer films, set-feature-setting with Feature films, Name secondsPerFilm.";
        return null;
    }

    /// <summary>
    /// make-film: the production's newest READY board, imagined, whose film was not asked for yet. The board's own stream says it is wanted
    /// (CorrelationId = the board's id, filled in here); the film lane does the rest. Refused, each in words: the production missing or archived,
    /// its project archived, BRIEF_REQUIRED (the cut is a render, and nothing renders without one), NO_READY_BOARD, BOARD_OF_PAGES, FILM_ASKED (its
    /// film was asked for already: get-production's flow says how it stands), DAILY_LIMIT (the keyframes' board, the film) and FILM_TOO_LONG.
    /// </summary>
    private static async Task<string?> EnrichMakeFilmAsync(CloudEventRequest ce, string tenantId, IDataReader reader, AppSettings? settings, CompositionExpectations? expectations = null)
    {
        var data = Payload(ce);
        if (data is null) return "The payload is not a JSON object.";
        if (NotText(data, ["ProductionId"]) is { } notText) return notText;
        var productionId = Str(data, "ProductionId")?.ToLowerInvariant();
        if (productionId is null || !Guid.TryParse(productionId, out _)) return "ProductionId must be the production's uuid: the production whose storyboard is made into a film.";
        var (okProduction, production) = await reader.TryGetProductionAsync(tenantId, productionId);
        if (!okProduction) return "The production store could not be read; try again.";
        if (production is null) return $"No production '{productionId}' for this tenant: list-productions shows the project's videos and storyboards.";
        if (string.Equals(production.Status, "archived", StringComparison.OrdinalIgnoreCase)) return $"Production '{productionId}' is archived: it takes no more work.";
        var (okProject, project) = await reader.TryGetProjectAsync(tenantId, production.ProjectId);
        if (!okProject) return "The project store could not be read; try again.";
        if (project is null || !project.IsActive) return $"Project '{production.ProjectId}' is archived: its library is expiring, so nothing new is made in it.";
        // A record-brief this edge forwarded a moment ago is waited for, as design-storyboard waits for it, so the two can go back to back.
        var (briefed, _, unbriefed) = await ReachExpectedAsync(production, tenantId, reader, settings, expectations);
        if (unbriefed is not null) return unbriefed;
        production = briefed!;
        if (production.Brief is null)
            return "BRIEF_REQUIRED: this production has no brief yet, and the film ends in a cut, which is a render: record-brief (CorrelationId = the production id) with the person's Request in THEIR words, your Summary and Decisions = [], then send make-film again.";

        var (okBoards, boards) = await Storyboards.BoardsAsync(reader, tenantId, production.ProjectId, productionId, seen => seen.Any(b => !Storyboards.IsKeyframes(b) && b.Status == "ready"));
        if (!okBoards) return "The asset store could not be read; try again.";
        var ready = boards.FirstOrDefault(b => !Storyboards.IsKeyframes(b) && b.Status == "ready" && b.PurgedAt is null);
        if (ready?.Storyboard is not { } board || Storyboards.Stored(ready).Count == 0)
            return "NO_READY_BOARD: this production has no finished storyboard to make a film of. Design one first (design-a-storyboard; with Film true the film follows by itself), or, when one is being drawn, wait for it.";
        if (!board.Imagined)
            return $"BOARD_OF_PAGES: storyboard '{ready.CorrelationId}' was drawn from a site's pages, and those pages are real already: a film is made of an imagined story (a board designed with Imagined true). For a video of the site, record it (record-walkthrough).";
        if (board.FilmWanted)
            return $"FILM_ASKED: the film of storyboard '{ready.CorrelationId}' was asked for already: get-production's flow says how it stands. To shoot it again once it has stopped, shoot-film; to cut it again, cut-film.";

        var (okAccount, account) = await reader.TryGetUserProfileAsync(tenantId);
        if (!okAccount) return "The account store could not be read; try again.";
        // Its keyframes are a board of their own, unless they were made from it already (the realistic preset's, or derive-keyframes).
        var hasKeyframes = boards.Any(b => Storyboards.IsKeyframes(b) && b.Status == "ready" && b.PurgedAt is null
            && string.Equals(b.Storyboard?.DerivedFrom ?? Storyboards.IdOf(b.SourceAssetId), ready.CorrelationId, StringComparison.OrdinalIgnoreCase));
        if (!hasKeyframes)
        {
            var perDay = FeatureSettings.ValueOf(settings, account, FeatureSettings.Storyboards, FeatureSettings.BoardsPerDay);
            var (okCount, started) = await BoardsStartedAsync(reader, tenantId, expectations);
            if (!okCount) return "The asset store could not be read; try again.";
            if (started >= perDay)
                return $"DAILY_LIMIT: the film's keyframes are a storyboard of their own, and this account has started {started} storyboards in the last 24 hours (its storyboards boardsPerDay setting allows {perDay}).{await FreesUpAsync(reader, tenantId, "storyboard", started, perDay, 1)} Ask for the film then — or, when the person asks for more, set-feature-setting with Feature storyboards, Name boardsPerDay.";
        }
        if (await CheckFilmLimitsAsync(Storyboards.Stored(ready).Select(p => p.Timing), tenantId, reader, settings, account) is { } limit) return limit;

        data["CorrelationId"] = ready.CorrelationId!.Trim().ToLowerInvariant();
        data["ProductionId"] = productionId;
        ce.Data = data;
        return null;
    }
}
