using System.Globalization;
using System.Text.RegularExpressions;
using Contracts.Model.Composing;
using Contracts.Model.Writing;

namespace Services;

/// <summary>
/// A production's film (2026-10-08, Synion.Docs#60): the vocabulary the edge and the reads share — the asset's id, the source of its
/// clips, and how long a clip lasts from its panel's timing words (the Generator's own Films.SecondsOf: the same rule, so the edge bounds
/// a film by what it will cost before the studio is asked).
/// </summary>
public static class Films
{
    public const string Kind = "film";
    public const string AssetPrefix = "asset://film/";
    /// <summary>The source of a film's clip asset (kind clip, sourceAssetId the film): it lives and goes with its film.</summary>
    public const string ClipSource = "film";
    public const string FeatureId = "films";
    public const double DefaultSeconds = 3, MinSeconds = 2, MaxSeconds = 10;

    public static string AssetIdOf(string filmId) => AssetPrefix + filmId.Trim().ToLowerInvariant();

    public static string? IdOf(string? assetId) =>
        assetId is { } id && id.StartsWith(AssetPrefix, StringComparison.OrdinalIgnoreCase) && Guid.TryParse(id[AssetPrefix.Length..], out _)
            ? id[AssetPrefix.Length..].ToLowerInvariant()
            : null;

    public static bool Is(AssetDto? asset) => asset is not null && string.Equals(asset.Kind, Kind, StringComparison.OrdinalIgnoreCase);

    /// <summary>A render that is a film's cut (2026-10-08): its footage is a film, not a recording.</summary>
    public static bool IsCut(AssetDto render) => IdOf(render.FootageAssetId) is not null;

    /// <summary>The clips of a film a cut can take (2026-10-08, Synion.Docs#61): shot, their file there, measured, as the asset the read model made of each, in panel order.</summary>
    public static IReadOnlyList<FilmClipDto> Cuttable(AssetDto film) =>
        (film.Film?.Clips ?? []).Where(c => c is { IsReady: true, StorageKey.Length: > 0, AssetId.Length: > 0, DurationMs: >= MinClipMs }).OrderBy(c => c.Index).ToList();

    /// <summary>The clips the production's cut keeps (choose-clips): its choice when it is of this film, every cuttable clip otherwise; in panel order.</summary>
    public static IReadOnlyList<FilmClipDto> KeptIn(AssetDto film, ProductionDto production)
    {
        var cuttable = Cuttable(film);
        if (!string.Equals(production.CutFilmId, film.CorrelationId, StringComparison.OrdinalIgnoreCase) || production.CutClips.Count == 0) return cuttable;
        return cuttable.Where(c => production.CutClips.Contains(c.Index)).ToList();
    }

    /// <summary>
    /// The scenes of <paramref name="script"/> that are clips of the cut (2026-10-19, Synion.Docs#61 slice 2), by the clip asset each is cut
    /// from: a film's script (submit-script with FilmId) has one scene per kept clip, each saying its panel's words.
    /// </summary>
    public static Dictionary<string, SceneDto> ScenesOf(ScriptDto script, IReadOnlyList<FilmClipDto> kept)
    {
        var clips = kept.Where(c => c.AssetId is { Length: > 0 }).Select(c => c.AssetId!.Trim().ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var byClip = new Dictionary<string, SceneDto>(StringComparer.Ordinal);
        foreach (var scene in script.Scenes.OrderBy(s => s.Index))
            if (scene.CaptureId?.Trim().ToLowerInvariant() is { Length: > 0 } from && clips.Contains(from)) byClip.TryAdd(from, scene);
        return byClip;
    }

    /// <summary>Whether <paramref name="script"/> is a script of the cut: a scene for every clip it keeps.</summary>
    public static bool Voices(ScriptDto script, IReadOnlyList<FilmClipDto> kept) => kept.Count > 0 && ScenesOf(script, kept).Count == kept.Count;

    /// <summary>The shortest clip a cut takes: the Renderer's shortest scene.</summary>
    public const int MinClipMs = 500;

    private static readonly Regex Range = new(@"(\d{1,2}):(\d{2})\s*[–—-]\s*(\d{1,2}):(\d{2})", RegexOptions.CultureInvariant);
    private static readonly Regex Number = new(@"(\d+(?:[.,]\d+)?)\s*(?:s\b|sec|second)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>How long a clip lasts, from its panel's timing words: a range is its span, a length is that, anything else 3 s; always 2 to 10 s.</summary>
    public static double SecondsOf(string? timing)
    {
        double seconds = DefaultSeconds;
        if (!string.IsNullOrWhiteSpace(timing))
        {
            if (Range.Match(timing) is { Success: true } r)
                seconds = (int.Parse(r.Groups[3].Value) * 60 + int.Parse(r.Groups[4].Value)) - (int.Parse(r.Groups[1].Value) * 60 + int.Parse(r.Groups[2].Value));
            else if (Number.Match(timing) is { Success: true } n)
                seconds = double.Parse(n.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
        }
        return Math.Clamp(seconds, MinSeconds, MaxSeconds);
    }
}
