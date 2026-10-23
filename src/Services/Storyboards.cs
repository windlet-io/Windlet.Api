using Contracts;
using Contracts.Model.Composing;

namespace Services;

/// <summary>
/// A production's storyboard (2026-10-04): the vocabulary the edge, the reads and the storyboard link share — the asset's id,
/// the studio's two predefined styles, the image types a style sample may be, and which panels have a picture in storage.
/// The drawing is Synion.Generator's (its Storyboarding aggregate, behind one seam per provider); nothing here names a
/// provider's own words, and the predefined styles' drawing specs and reference sheets live with the Generator.
/// </summary>
public static class Storyboards
{
    public const string Kind = "storyboard";
    public const string AssetPrefix = "asset://storyboard/";
    /// <summary>The one provider that draws in this slice, on the ACCOUNT's own key: there is no platform key for drawing.</summary>
    public const string Provider = "openai";
    public const int MaxSamples = 5;
    /// <summary>
    /// How long a panel holds on screen (2026-10-21, Sudio.Docs#127): every panel written from now on says it in seconds, so the board
    /// adds up to a length read against the brief's target. Its Timing says ONE length: seconds anywhere in its words ("4 s", "Hold 3 sec",
    /// "4.5 seconds"), minutes and seconds ("1 min 30 s"), a number alone ("4"), or a clock range "0:12-0:16" (its span); from half a
    /// second to two minutes. Null when it says none ("a beat": a board from before, whose Timing was free words), more than one ("3-4 s",
    /// "12 s mark, 4 s hold": which one the person meant is theirs to say), or one past those bounds (<see cref="LengthOf"/> reads it).
    /// </summary>
    public static double? SecondsOf(string? timing) => LengthOf(timing) is { } s && s >= MinPanelSeconds && s <= MaxPanelSeconds ? s : null;

    /// <summary>The ONE length a Timing says, in seconds, whatever its bounds; null when it says none or more than one.</summary>
    public static double? LengthOf(string? timing)
    {
        if (string.IsNullOrWhiteSpace(timing)) return null;
        var ranges = TimingRange.Matches(timing);
        var minutes = TimingMinutes.Matches(timing);
        var seconds = TimingSeconds.Matches(timing);
        // A span of numbers with no clock ("3-4 s", "5-10 s") is two lengths, not one.
        if (TimingSpan.IsMatch(timing) || ranges.Count > 1 || minutes.Count > 1 || seconds.Count > 1) return null;
        if (ranges.Count == 1)
        {
            if (minutes.Count > 0 || seconds.Count > 0) return null;
            var r = ranges[0];
            return Whole(r.Groups[3]) * 60 + Whole(r.Groups[4]) - (Whole(r.Groups[1]) * 60 + Whole(r.Groups[2]));
        }
        if (minutes.Count == 1 || seconds.Count == 1)
            return (minutes.Count == 1 ? Number(minutes[0].Groups[1]) * 60 : 0) + (seconds.Count == 1 ? Number(seconds[0].Groups[1]) : 0);
        return TimingNumber.Match(timing) is { Success: true } n ? Number(n.Groups[1]) : null;

        static double Whole(System.Text.RegularExpressions.Group g) => int.Parse(g.Value, System.Globalization.CultureInfo.InvariantCulture);
        static double Number(System.Text.RegularExpressions.Group g) => double.Parse(g.Value.Replace(',', '.'), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Whether two Timings say the same: the same words, or the same one length.</summary>
    public static bool SameLength(string? a, string? b) =>
        string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.Ordinal) || (SecondsOf(a) is { } x && SecondsOf(b) is { } y && x == y);

    public const double MinPanelSeconds = 0.5, MaxPanelSeconds = 120;
    private const System.Text.RegularExpressions.RegexOptions TimingOptions = System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase;
    private static readonly System.Text.RegularExpressions.Regex TimingRange = new(@"(\d{1,2}):(\d{2})\s*[–—-]\s*(\d{1,2}):(\d{2})", TimingOptions);
    private static readonly System.Text.RegularExpressions.Regex TimingSpan = new(@"(?<![\d:.,])\d+(?:[.,]\d+)?\s*(?:s|sec|secs|seconds?)?\s*[–—-]\s*\d+(?:[.,]\d+)?(?![\d:])", TimingOptions);
    private static readonly System.Text.RegularExpressions.Regex TimingMinutes = new(@"(?<![\d.,])(\d{1,3}(?:[.,]\d+)?)\s*(?:m|min|mins|minutes?)(?![a-z])", TimingOptions);
    private static readonly System.Text.RegularExpressions.Regex TimingSeconds = new(@"(?<![\d.,])(\d{1,3}(?:[.,]\d+)?)\s*(?:s|sec|secs|seconds?)\b", TimingOptions);
    private static readonly System.Text.RegularExpressions.Regex TimingNumber = new(@"^\s*[~≈]?\s*(\d{1,3}(?:[.,]\d+)?)\s*$", TimingOptions);

    /// <summary>A panel's seconds as its Timing is kept from now on: "4 s", "2.25 s" (never rounded away).</summary>
    public static string TimingOf(double seconds) => $"{seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} s";

    /// <summary>The refusal of a panel whose Timing is not one length a panel can hold, naming the field and what is wrong with it.</summary>
    public static string TimingRequired(string field, string? timing = null)
    {
        var bounds = $"from {MinPanelSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)} to {MaxPanelSeconds} s";
        var what = LengthOf(timing) is { } s ? $"says {TimingOf(s)}, and a panel holds {bounds}"
            : string.IsNullOrWhiteSpace(timing) ? "says no length" : "does not say one length";
        return $"TIMING_REQUIRED: {field} {what}. Every panel says how long it holds on screen, ONE length in seconds (\"4 s\"; \"1 min 30 s\"; a clock range \"0:12-0:16\" is its span; {bounds}): the board adds them up against the length the person asked for (the brief's TargetSeconds, record-brief).";
    }

    /// <summary>The Generator's panel size (STORYBOARD_IMAGE_SIZE): what a panel that was never measured is shown at.</summary>
    public const int DefaultWidth = 1536;
    public const int DefaultHeight = 1024;

    /// <summary>
    /// One of the studio's predefined styles: the id an agent sends (Style.Preset), and the name and the description a PERSON
    /// chooses it by. The Generator holds what each one draws.
    /// </summary>
    public sealed record Preset(string Id, string Name, string Description);

    /// <summary>
    /// The studio's predefined styles, the default first. THE one place their names and descriptions for people are written:
    /// list-storyboard-styles, the edge's refusals and the recipes read them here, and a test holds the schema's text to them.
    /// </summary>
    public static readonly IReadOnlyList<Preset> Presets =
    [
        new("minimal", "minimal", "clean line art"),
        new("hitchcock", "rich drawing", "pencil and charcoal, like 1950s film boards"),
        new("realistic", "realistic", "photographs for a film: drawn in pencil first, then every panel made a photograph")
    ];

    /// <summary>
    /// The realistic preset (2026-10-18, Synion.Docs#59): a NEW imagined board the person wants as photographs. It is drawn in pencil
    /// (<see cref="RealisticDrawnIn"/>) and the edge stamps Keyframes, so the board's completion makes storyboard-pm derive its keyframes.
    /// A board the person already has is made real with derive-keyframes, never with this preset.
    /// </summary>
    public const string RealisticPreset = "realistic";
    public const string RealisticDrawnIn = "hitchcock";

    /// <summary>The style a storyboard is drawn in when the person named none (owner, 2026-10-04): the agent says which was used and that another can be asked for.</summary>
    public const string DefaultPreset = "minimal";

    public static bool IsPreset(string? id) => id is not null && Presets.Any(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    /// <summary>
    /// The styles a board can be DRAWN in, as a person hears them: "minimal (clean line art) or rich drawing (pencil and charcoal, like 1950s
    /// film boards)". Never realistic: it is not a look for a board the person has (that board is made into photographs with derive-keyframes,
    /// the 2026-10-08 misroute), and the edge refuses it on a production that has one.
    /// </summary>
    public static string PresetNames => string.Join(" or ", Presets.Where(p => p.Id != RealisticPreset).Select(p => $"{p.Name} ({p.Description})"));

    /// <summary>The realistic preset as a person hears it: for a NEW imagined story only.</summary>
    public static string RealisticWords => $"a new story can also be asked for as {Presets.Single(p => p.Id == RealisticPreset).Name} ({Presets.Single(p => p.Id == RealisticPreset).Description})";

    /// <summary>The presets as an agent sends them: "minimal (clean line art) or hitchcock (rich drawing: pencil and charcoal, like 1950s film boards)".</summary>
    public static string PresetWords => string.Join(" or ", Presets.Select(p => p.Id == p.Name ? $"{p.Id} ({p.Description})" : $"{p.Id} ({p.Name}: {p.Description})"));

    /// <summary>How a style is taken from the person's own images, and from their words: what list-storyboard-styles answers beside the presets.</summary>
    public static readonly string SamplesWords = $"Up to {MaxSamples} of the person's own images of the look they want (PNG, JPEG or WebP): bring each into the production's project (import-asset Kind image, or request-upload), wait for get-asset to say ready, and name them in design-storyboard's Style.SampleAssetIds. The drawing takes their technique, line, tone and palette, never their content.";
    public const string DirectionsWords = "The look in the person's own words, a sentence (up to 600 characters), sent as design-storyboard's Style.Directions.";

    /// <summary>The one sentence an agent says when the person asks how a storyboard can be styled.</summary>
    public static string Say => $"You can ask for {PresetNames}, or give up to five sample images and the style is taken from them, or describe the look in a sentence; {RealisticWords}.";

    /// <summary>What a style sample may be: the image types the drawing provider reads.</summary>
    public static readonly string[] SampleContentTypes = ["image/png", "image/jpeg", "image/webp"];

    public static string AssetIdOf(string storyboardId) => AssetPrefix + storyboardId.Trim().ToLowerInvariant();

    /// <summary>The storyboard id an asset id names (its uuid), or null when it is not a storyboard's.</summary>
    public static string? IdOf(string? assetId) =>
        assetId is { } id && id.StartsWith(AssetPrefix, StringComparison.OrdinalIgnoreCase) && Guid.TryParse(id[AssetPrefix.Length..], out _)
            ? id[AssetPrefix.Length..].ToLowerInvariant()
            : null;

    public static bool Is(AssetDto? asset) => asset is not null && string.Equals(asset.Kind, Kind, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A film's keyframes (2026-10-08, derive-keyframes): a storyboard made FROM a ready one, its panels that board's redrawn as photographs.
    /// It is never the production's plan: the plan a change follows and a storyboard link shows is the newest board designed itself.
    /// </summary>
    public static bool IsKeyframes(AssetDto? asset) => Is(asset) && (!string.IsNullOrWhiteSpace(asset!.Storyboard?.DerivedFrom) || IdOf(asset.SourceAssetId) is not null);

    /// <summary>How long after a realistic board is ready its keyframes were asked for on their own; the film lane (Sudio.Docs#92) carries a board for <see cref="FlowLanes.Window"/>.</summary>
    public static readonly TimeSpan KeyframesDueWindow = TimeSpan.FromHours(24);

    /// <summary>
    /// A board's keyframes are coming on their own (Synion.Docs#59): <paramref name="plan"/> is the production's plan (its newest ready board,
    /// the one derive-keyframes takes, its pictures not purged), it was asked for in the realistic preset, it was ready within
    /// <see cref="KeyframesDueWindow"/>, no newer version of it is being drawn (a change the person made: they ask once it is ready), and no
    /// keyframe board of <paramref name="boards"/> (the production's, newest first) was made from it, ready, drawing or failed. storyboard-pm
    /// asked for them while this held (the film lane does now, Sudio.Docs#92), and derive-keyframes does not
    /// count them against the day: the board counted them when it was designed.
    /// </summary>
    public static bool KeyframesComing(AssetDto plan, IEnumerable<AssetDto> boards, DateTime nowUtc) =>
        plan.Storyboard is { KeyframesWanted: true } && plan.PurgedAt is null && plan.ReadyAt is { } ready && nowUtc - ready <= KeyframesDueWindow
        && !boards.Any(b => !IsKeyframes(b) && b.Status == "pending" && b.PurgedAt is null && b.CreatedAt > plan.CreatedAt)
        && !boards.Any(b => IsKeyframes(b) && string.Equals(b.Storyboard?.DerivedFrom ?? IdOf(b.SourceAssetId), plan.CorrelationId, StringComparison.OrdinalIgnoreCase));

    /// <summary>How many of a production's boards one read asks for, newest first.</summary>
    public const int BoardsRead = 50;

    /// <summary>
    /// A production's boards, newest first, read page by page until <paramref name="enough"/> says what is wanted has been seen or none is
    /// left (Copilot's review of Synion.Api#73): the daily limit bounds a day, not a production's history, so no answer stops at one page.
    /// </summary>
    public static async Task<(bool Success, List<AssetDto> Boards)> BoardsAsync(IDataReader reader, string tenantId, string projectId, string productionId, Func<IReadOnlyList<AssetDto>, bool> enough,
        bool withRemoved = false)
    {
        var boards = new List<AssetDto>();
        string? cursor = null;
        do
        {
            var page = await reader.TryGetAssetsAsync(tenantId, projectId, productionId, Kind, null, BoardsRead, cursor, null, null);
            if (!page.Success) return (false, boards);
            // A board removed on its own (Sudio.Docs#42) is no longer one of the production's: nothing follows it, nothing shows it. Only
            // what the person gave is looked for on removed boards too (withRemoved): their own picture of the cast is still theirs.
            boards.AddRange(page.Assets.Where(b => withRemoved || b.PurgedAt is null));
            cursor = page.NextCursor;
        } while (cursor is not null && !enough(boards));
        return (true, boards);
    }

    /// <summary>The source of a drawn panel's own image asset (its sourceAssetId is the storyboard): it lives and goes with its storyboard.</summary>
    public const string PanelSource = "storyboard";

    /// <summary>A drawn panel's own picture: an image asset made from a storyboard.</summary>
    public static bool IsPanelImage(AssetDto? asset) =>
        asset is not null && string.Equals(asset.Kind, "image", StringComparison.OrdinalIgnoreCase) && string.Equals(asset.Source, PanelSource, StringComparison.OrdinalIgnoreCase)
        && IdOf(asset.SourceAssetId) is not null;

    /// <summary>
    /// Where a panel's frame was taken, as a page ANYONE can open shows it (the storyboard link): the page's address without its
    /// query and fragment, which are the recorded site's own and may carry what only the person should see. Null when it is not
    /// an http(s) address.
    /// </summary>
    public static string? PublicPageUrl(string? pageUrl) =>
        Uri.TryCreate(pageUrl?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.GetLeftPart(UriPartial.Path)
            : null;

    /// <summary>
    /// The panels whose picture is in storage — drawn, with a key — in panel order. A panel whose picture was purged (its
    /// production archived, the janitor past) reads "purged" with no key, and is not one of them.
    /// </summary>
    public static IReadOnlyList<StoryboardPanelDto> Stored(AssetDto board) =>
        board.Storyboard?.Panels.Where(p => p.IsReady && !string.IsNullOrWhiteSpace(p.StorageKey)).OrderBy(p => p.Index).ToList() ?? [];

    /// <summary>
    /// What remove-asset answers for one panel's picture (2026-10-04): it goes with its storyboard, which is removed whole (2026-10-23,
    /// Sudio.Docs#42) or with its production.
    /// </summary>
    public const string NotRemovedAlone = "Remove the storyboard instead (remove-asset with the storyboard's id): its pictures go with it, but for those another board of the production still shows. Archiving the production also lets them expire.";
}
