using System.Text.Json.Nodes;
using Contracts;
using Contracts.Model;
using Contracts.Model.Composing;

namespace Services;

/// <summary>
/// A REHEARSAL FOR A PRODUCTION'S BOARD (2026-10-22, Sudio.Docs#51): rehearse-walkthrough with ProductionId and Board, which Sudio carries on
/// to the storyboard by itself (<see cref="StoryboardFlows"/>). Everything design-storyboard would refuse that can be known before the walk
/// is refused here, by the same name, so nothing is walked for a board that cannot be drawn: the brief, the account's OpenAI key, the
/// style, the panels the account allows, the day's boards, the person's words for a production that has a board, and a board that stops
/// before the walk does. The Capturer drops a board whose panels name a step twice or one the walk does not have: refused here first.
/// </summary>
public static partial class CompositionEnricher
{
    private static async Task<string?> CheckRehearsalBoardAsync(JsonObject data, JsonArray steps, ProductionDto? production, string tenantId, IDataReader reader, AppSettings? settings,
        CompositionExpectations? expectations)
    {
        if (data["Board"] is null) return production is null ? null
            : "A rehearsal names ProductionId only to draw that production's storyboard from it: send Board too (its Title and, per step worth showing, Panels[].Step and Words), or leave ProductionId out to look at the pages only.";
        if (data["Board"] is not JsonObject board) return "Board must be an object: Title, Panels (one per step worth showing: Step, Words, Camera), and Style, Cast or Request when they apply.";
        if (production is null) return "Board draws a production's storyboard from this rehearsal: send ProductionId, the production it is for (start-production first for a storyboard on its own).";
        if (NotText(board, ["Title", "Cast", "Request"], "Board.") is { } notText) return notText;
        if (string.IsNullOrWhiteSpace(Text(board["Title"]))) return "Board.Title is required: what the storyboard is of, in the person's words.";
        if (board["Panels"] is not JsonArray panels || panels.Count == 0)
            return "Board.Panels is required: one per step worth showing, each with Step (1 = the walk's first step) and Words (what is said or read over it). Sudio writes what each panel shows from that step's page.";
        var taken = new HashSet<int>();
        for (var i = 0; i < panels.Count; i++)
        {
            if (panels[i] is not JsonObject panel || panel["Step"] is not JsonValue v || !v.TryGetValue<int>(out var step))
                return $"Board.Panels[{i}].Step must be the number of the step it shows (1 = the walk's first step).";
            if (step < 1 || step > steps.Count) return $"Board.Panels[{i}].Step is {step}, and the walk has {steps.Count} steps: name one of them (1 to {steps.Count}).";
            if (!taken.Add(step)) return $"Board.Panels[{i}] shows step {step}, which another panel shows already: one panel per step.";
        }
        // The board shows the flow up to its goal (as design-storyboard holds a new board of a site): its last panel shows the walk's last
        // step that does something.
        var kinds = steps.Select(s => Text((s as JsonObject)?["Kind"])?.Trim().ToLowerInvariant()).ToList();
        var lastAction = kinds.FindLastIndex(k => k is "click" or "type" or "navigate" or "upload") + 1;
        if (lastAction > taken.Max())
            return $"BOARD_STOPS_SHORT: the board's last panel shows step {taken.Max()}, and the walk goes on to step {lastAction}. A storyboard shows the flow up to its goal: add a panel for the walk's last step, or, when the person wanted only part of the flow, rehearse only that part.";

        // A record-brief this edge forwarded a moment ago is waited for, as design-storyboard waits for it.
        var (briefed, _, unbriefed) = await ReachExpectedAsync(production, tenantId, reader, settings, expectations);
        if (unbriefed is not null) return unbriefed;
        production = briefed!;
        if (production.Brief is null)
            return "BRIEF_REQUIRED: this production has no brief yet: record-brief (CorrelationId = the production id) with the person's Request in THEIR words, your Summary (the board as planned: the site and its flow; the style) and Decisions = [], then send rehearse-walkthrough again.";

        var (okAccount, account) = await reader.TryGetUserProfileAsync(tenantId);
        if (!okAccount) return "The account store could not be read; try again.";
        var feature = FeatureCatalogue.Find(settings, FeatureSettings.Storyboards);
        var provider = feature is null ? Storyboards.Provider : FeatureModels.EffectiveProvider(feature, account);
        if (string.Equals(provider, Storyboards.Provider, StringComparison.Ordinal) && account?.ModelProviderKeys.GetValueOrDefault(Storyboards.Provider) is not { Ciphertext.Length: > 0 })
            return $"PROVIDER_KEY_MISSING: a storyboard is drawn only on the account's OWN OpenAI key, a few cents a panel billed to it, and this account has none. Tell the person in one plain sentence, and rehearse nothing for the board until it is there: they set their OpenAI key on their account page, under Integrations ({(settings?.SiteUrl ?? "https://sudio.io").TrimEnd('/')}/tenants/{tenantId}/account#integrations). Never ask for the key in the conversation.";

        var styled = new JsonObject();
        if (board["Style"] is { } style) styled["Style"] = style.DeepClone();
        var (styleRefusal, _) = await CheckStoryboardStyleAsync(styled, tenantId, production.ProjectId, reader);
        if (styleRefusal is not null) return $"Board.{styleRefusal}";
        if (styled["Style"] is JsonObject chosen && string.Equals(Text(chosen["Preset"]), Storyboards.RealisticPreset, StringComparison.Ordinal))
            return "REALISTIC_NEEDS_IMAGINED: the realistic preset makes photographs of an imagined story, and this board is drawn from a website's pages, which are real already. Draw it in another style (minimal or hitchcock), or leave Board.Style out.";

        var maxPanels = FeatureSettings.ValueOf(settings, account, FeatureSettings.Storyboards, FeatureSettings.MaxPanels);
        // A board that ends on a click closes on the page it opened: one panel more than the agent wrote.
        var drawn = panels.Count + (kinds[taken.Max() - 1] == "click" && taken.Max() > 1 ? 1 : 0);
        if (drawn > maxPanels)
            return $"TOO_MANY_PANELS: this board has {drawn} panels and the account allows {maxPanels} in one storyboard (its storyboards maxPanels setting). Show fewer steps, or, when the person asks for longer boards, set-feature-setting with Feature storyboards, Name maxPanels.";
        var perDay = FeatureSettings.ValueOf(settings, account, FeatureSettings.Storyboards, FeatureSettings.BoardsPerDay);
        var (okCount, started) = await BoardsStartedAsync(reader, tenantId, expectations);
        if (!okCount) return "The asset store could not be read; try again.";
        if (started + 1 > perDay)
            return $"DAILY_LIMIT: this account has started {started} storyboards in the last 24 hours, and its storyboards boardsPerDay setting allows {perDay}.{await FreesUpAsync(reader, tenantId, "storyboard", started, perDay, 1)} Rehearse for the board then — or, when the person asks for more, set-feature-setting with Feature storyboards, Name boardsPerDay.";

        // A board the person has (or one being drawn) is changed by this one: their words come with it, as design-storyboard's Request.
        var (okBoards, boards) = await Storyboards.BoardsAsync(reader, tenantId, production.ProjectId, production.Id, seen => seen.Any(StandingBoard));
        if (!okBoards) return "The asset store could not be read; try again.";
        if (boards.Any(StandingBoard) && string.IsNullOrWhiteSpace(Text(board["Request"])))
            return "REQUEST_REQUIRED: this production has a storyboard already, so this board changes it: send Board.Request, what the person asked for in their own words. It is noted on the production's brief as a steering decision.";
        if (!boards.Any(StandingBoard)) board.Remove("Request");
        return null;
    }

    private static bool StandingBoard(AssetDto b) => !Storyboards.IsKeyframes(b) && b.Status is "ready" or "pending" && b.PurgedAt is null;
}
