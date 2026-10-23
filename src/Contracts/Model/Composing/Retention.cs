namespace Contracts.Model.Composing;

/// <summary>
/// How long the studio keeps what nothing points at. ONE document (retention.json — in production a single ConfigMap
/// shared with Synion.ProcessManagers) so the date the edge SHOWS a person is the date the janitor will act on. Two
/// copies of this number would put a countdown on a page that the sweep then ignores, which is worse than no
/// countdown at all.
/// </summary>
public class RetentionPolicy
{
    /// <summary>Whether the janitor removes unreferenced assets at all. Off means nothing is ever dated by this rule.</summary>
    public bool SweepUnused { get; set; }

    /// <summary>How long an unreferenced asset is kept before the sweep takes it.</summary>
    public int UnusedAfterDays { get; set; } = 30;
}

/// <summary>
/// What holds an asset: the ids a project's live productions name - in a slot, at ANY place in the cut, or as the source
/// of a scene of the script they chose - plus the project's own logo. Built once per read and asked about many times —
/// the alternative is a join per asset, which is how a page of 200 becomes 200 queries.
/// </summary>
public sealed class Holdings
{
    private readonly HashSet<string> _assets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _takes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _captures = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>An ARCHIVED production holds nothing: it takes no more changes and cannot be rendered again.</summary>
    public static Holdings Of(IEnumerable<ProductionDto> productions, IEnumerable<string?> logoAssetIds, IEnumerable<Writing.ScriptDto>? scripts = null)
    {
        var h = new Holdings();
        var written = (scripts ?? []).Where(s => !string.IsNullOrWhiteSpace(s.Id)).GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var p in productions)
        {
            if (string.Equals(p.Status, "archived", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var id in new[] { p.FootageAssetId, p.IntroAssetId, p.MusicAssetId })
                if (!string.IsNullOrWhiteSpace(id)) h._assets.Add(id!);
            // EVERY card the cut carries, not only the one that opens it. Until 2026-09-19 only the intro was held: on
            // synion.io the closing card of a rendered video carried an expiry a week out, and the janitor would have
            // taken it from under the video that plays it.
            foreach (var card in p.Placements)
                if (!string.IsNullOrWhiteSpace(card.AssetId)) h._assets.Add(card.AssetId.Trim());
            // What the chosen script is CUT FROM: its own recording, and every other recording, clip or render a scene
            // names (submit-script SourceAssetId, 2026-09-17). Those are footage of this video as much as the slot is.
            if (!string.IsNullOrWhiteSpace(p.ScriptId) && written.TryGetValue(p.ScriptId!, out var script))
            {
                if (!string.IsNullOrWhiteSpace(script.CaptureId)) h._assets.Add(script.CaptureId.Trim());
                foreach (var scene in script.Scenes)
                    if (!string.IsNullOrWhiteSpace(scene.CaptureId)) h._assets.Add(scene.CaptureId!.Trim());
            }
            // A supporting asset in a named role is held like a slot (2026-09-18, #5): a watermark nobody else uses must not be swept from under the video that draws it.
            foreach (var a in p.Attachments)
                if (!string.IsNullOrWhiteSpace(a.AssetId)) h._assets.Add(a.AssetId);
            if (!string.IsNullOrWhiteSpace(p.NarrationId)) h._takes.Add(p.NarrationId!);
        }
        foreach (var logo in logoAssetIds)
            if (!string.IsNullOrWhiteSpace(logo)) h._assets.Add(logo!);
        foreach (var id in h._assets.Where(i => i.StartsWith(Assets.CapturePrefix, StringComparison.OrdinalIgnoreCase)))
            h._captures.Add(id[Assets.CapturePrefix.Length..]);
        return h;
    }

    /// <summary>
    /// The answer when the store could not be read: everything is held, so nothing is shown a countdown. A failed read
    /// must never read as "nothing points at this" — that puts an expiry date on a video's own footage.
    /// </summary>
    public static readonly Holdings Everything = new() { _holdsEverything = true };

    private bool _holdsEverything;

    public bool Holds(string assetId) => _holdsEverything || _assets.Contains(assetId);
    public bool HoldsTake(string? narrationId) => _holdsEverything || (!string.IsNullOrWhiteSpace(narrationId) && _takes.Contains(narrationId!));
    public bool HoldsCapture(string? captureUuid) => _holdsEverything || (!string.IsNullOrWhiteSpace(captureUuid) && _captures.Contains(captureUuid!));
}

/// <summary>The ONE place that decides what the studio keeps and what it lets go. The edge shows it; the janitor acts on it.</summary>
public static class Assets
{
    public const string CapturePrefix = "asset://capture/";
    /// <summary>A rehearsal (2026-10-04): a walk of a recording's steps with no video, one still per step. It has no file of its own.</summary>
    public const string RehearsalKind = "rehearsal";
    public const string RehearsalPrefix = "asset://rehearsal/";

    /// <summary>
    /// Every word the unused sweep can put on a purge record — THE list. The purge-asset schema's Reason enum must
    /// accept each one (a test holds it to this array): on 2026-09-14 the first night with unused candidates failed
    /// all twenty purges with INVALID_PAYLOAD because the schema knew only the expiry pass's two words.
    /// </summary>
    public static readonly string[] UnusedReasons = ["take-unused", "recording-unused", "card-unused", "frames-of-an-unused-recording", "voice-preview"];

    /// <summary>
    /// The word on the record of an asset purged because the asset it was MADE FROM went (a transcript of a recording,
    /// 2026-09-16). Never a command's reason — the Composer writes it on each Derived row — so it is not on the purge-asset
    /// enum; it is on the wire's retention description, and a test holds that description to this list.
    /// </summary>
    public static readonly string[] DerivedReasons = ["source-removed"];

    /// <summary>
    /// Why nothing points at this asset any more, or null when something does — or when it is a kind the sweep never
    /// touches: a RENDER (superseding and archiving already date those, and a render is what the person came for), an
    /// image the person imported or uploaded, audio, and a STORYBOARD (it follows its production). Those are theirs, and
    /// only remove-asset takes them.
    /// </summary>
    public static string? ReasonUnused(AssetDto a, Holdings held)
    {
        if (held.Holds(a.Id)) return null;
        // A MODULE KEY is a promise that something will follow it (describe-asset, name-the-modules): the person named
        // this asset so that a later video - another language, audience or client - can be built from it. A library
        // kept for next month is not "unused" because no script points at it this week (reported 2026-09-18: 46 keyed
        // clips, all dated). Taking the key off, or remove-asset, is how the person lets one go.
        if (!string.IsNullOrWhiteSpace(a.ModuleKey)) return null;
        return a.Kind?.ToLowerInvariant() switch
        {
            // A VOICE PREVIEW (2026-09-22) belongs to no take and never will: it was one sentence heard before a script was
            // bought. It is swept like any unused narration, which is what keeps a library of trials from growing forever —
            // and while it is here, a take that speaks those words copies it instead of buying them.
            "narration" when a.Preview == true => "voice-preview",
            "narration" => a.Narration is { } n && !string.IsNullOrWhiteSpace(n.NarrationId) && !held.HoldsTake(n.NarrationId)
                ? "take-unused" : null,
            "capture" => !held.HoldsCapture(a.Id.StartsWith(CapturePrefix, StringComparison.OrdinalIgnoreCase) ? a.Id[CapturePrefix.Length..] : null)
                ? "recording-unused" : null,
            // A FILM's clip (2026-10-08, Synion.Docs#60) follows its film as a panel's picture follows its board: no composition points at
            // one until the cut (#61), and "unused" would sweep every film. An archive of its production dates it with the film.
            "clip" when string.Equals(a.Source, "film", StringComparison.OrdinalIgnoreCase) => null,
            "clip" => "card-unused",
            // A STORYBOARD (2026-10-04) follows its production: a production may hold a storyboard and nothing else, so no
            // composition ever points at one and "unused" would sweep them all. An archive of its production or project dates it
            // and its panels' pictures, and the janitor takes the pictures; remove-asset does not take one on its own (yet).
            "storyboard" => null,
            // Only a recording's frames are swept as images. Every other image is the person's or follows its parent: a render's
            // poster, a recording's proof sheet, and a storyboard panel's picture (source storyboard, 2026-10-04) — held while its
            // storyboard lives, and dated with it by an archive of its production. A REHEARSAL's stills (2026-10-04) are frames
            // like a recording's (source capturer, the rehearsal's correlation id) and no production is ever cut from a rehearsal,
            // so they are unused from the start: kept for the one window, long enough to draw the storyboard from them.
            "image" => string.Equals(a.Source, "capturer", StringComparison.OrdinalIgnoreCase)
                ? (!held.HoldsCapture(a.CorrelationId) ? "frames-of-an-unused-recording" : null)
                : null,
            _ => null
        };
    }

    /// <summary>
    /// WHEN THIS ASSET'S BYTES GO, or null when nothing is going to take them. One date, on the field that already
    /// carried one.
    ///
    /// An expiry already WRITTEN (a project or production archived, a render superseded) is the answer whatever else
    /// is true: the janitor acts on it and the sweep skips anything that has one. Otherwise the sweep's own clock —
    /// created + the ONE configured window — but only for an asset nothing is using. The length alone would say a
    /// video's own footage goes a week after it was recorded, while the video still plays; that is the only reason
    /// this asks what holds the asset, and it asks exactly what the janitor asks.
    /// </summary>
    public static DateTime? ExpiryOf(AssetDto a, RetentionPolicy policy, Holdings held)
    {
        if (a.PurgedAt is not null) return null;            // already gone: purgedAt is the date that matters now
        if (a.ExpiresAt is { } written) return written;
        if (!policy.SweepUnused || !string.Equals(a.Status, "ready", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(a.ProjectId))
            return null;
        return ReasonUnused(a, held) is null ? null : a.CreatedAt.AddDays(Math.Max(0, policy.UnusedAfterDays));
    }
}
