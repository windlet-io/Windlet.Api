using System.Text.Json.Nodes;
using Contracts;
using Contracts.Model.Composing;

namespace Services;

/// <summary>
/// A BOARD OF A SITE SAYS WHAT THE SITE SAYS (2026-10-20, Sudio.Docs#129). A review of a real eight-panel board found panel 7 saying
/// "Choose Holiday" and panel 8 "Holiday type is selected" while the page offered "Floating Holiday" and the list held no "Holiday" at
/// all, and the board stopping at panel 8 with the dates and the submit still to come. Two facts the edge reads from the rehearsal the
/// panels are drawn from, never from the words themselves:
/// <list type="bullet">
/// <item>a panel names, as the page shows it, the label its own step clicked (the page that click opened) or the label the next step
/// clicks (the click it leads into) - LABEL_NOT_ON_PAGE otherwise, naming the labels and the page's others - when this command writes
/// that panel's words; a click on a thing with no words (a date's "14") holds nothing;</item>
/// <item>a new design is drawn from a rehearsal that reached its last step, and its last panel shows that step (REHEARSAL_INCOMPLETE,
/// BOARD_STOPS_SHORT otherwise).</item>
/// </list>
/// </summary>
public static partial class CompositionEnricher
{
    /// <summary>The panels this command writes the words of: a new panel, or a kept one sent with its own Shows or Words.</summary>
    private static HashSet<int> WrittenPanels(JsonArray panels)
    {
        var written = new HashSet<int>();
        for (var i = 0; i < panels.Count; i++)
            if (panels[i] is JsonObject p && (!Sent(p, "KeepFromPanel") || Sent(p, "Shows") || Sent(p, "Words")))
                written.Add(i);
        return written;
    }

    /// <summary>
    /// Holds the panels this command writes to what their page says, and a new board to its walk's end. A panel whose still is not a walk's
    /// (an image the person brought in) is not held. Only the written panels are read, and for a new board the last panel that has a walk
    /// step: a change that writes nothing reads nothing. <paramref name="whole"/> = a new board, not a change of one the person has (a panel
    /// command, or a design that follows a board): an edit is never refused for its board's old end. <paramref name="panelCommand"/> = the
    /// refusal names the panel commands' own fields (Description, Dialogue) and the panel as the page numbers it.
    /// </summary>
    private static async Task<string?> CheckPageWordsAsync(JsonArray panels, IReadOnlySet<int> written, bool whole, bool panelCommand, string tenantId, IDataReader reader,
        Dictionary<string, AssetDto?> frames, Dictionary<string, AssetDto?> walks)
    {
        const string unreadable = "The asset store could not be read; try again.";
        async Task<(bool Ok, (AssetDto Walk, int Step)? Found)> StepOf(int i)
        {
            if (panels[i] is not JsonObject panel || Text(panel["FrameAssetId"])?.Trim().ToLowerInvariant() is not { Length: > 0 } id) return (true, null);
            if (!frames.TryGetValue(id, out var frame))
            {
                var (ok, read) = await reader.TryGetAssetAsync(tenantId, id);
                if (!ok) return (false, null);
                frames[id] = frame = read;
            }
            foreach (var walkId in frame is null ? [] : WalksOf(frame))
            {
                if (!walks.TryGetValue(walkId, out var walk))
                {
                    var (ok, read) = await reader.TryGetAssetAsync(tenantId, walkId);
                    if (!ok) return (false, null);
                    walks[walkId] = walk = read;
                }
                var at = walk?.Steps?.FindIndex(s => Same(s.FrameAssetId, id)) ?? -1;
                if (at >= 0) return (true, (walk!, at));
            }
            return (true, null);
        }

        var off = new List<string>();
        foreach (var i in written.Where(i => i >= 0 && i < panels.Count).Order())
        {
            var (ok, found) = await StepOf(i);
            if (!ok) return unreadable;
            if (found is not { } here) continue;
            var steps = here.Walk.Steps!;
            // The click its own step made (the page that click opened, ClickPanel), or the click it leads into (the next step's); a panel
            // whose own step clicked a thing with no words (a date's "14") is not held.
            var own = steps[here.Step];
            if (own.Kind == "click" && Label(own.Text) is null) continue;
            // The next step only when it landed (a still was kept): the step a failed walk stopped on never happened.
            var next = here.Step + 1 < steps.Count && !string.IsNullOrWhiteSpace(steps[here.Step + 1].FrameAssetId) ? steps[here.Step + 1] : null;
            var labels = new List<string>();
            foreach (var step in new[] { own, next })
                if (step is { Kind: "click" } && Label(step.Text) is { } label && !labels.Contains(label, StringComparer.OrdinalIgnoreCase))
                    labels.Add(label);
            if (labels.Count == 0) continue;
            var panel = (JsonObject)panels[i]!;
            var said = Plain($"{Text(panel["Shows"])} {Text(panel["Words"])}");
            if (labels.Any(l => Names(said, l))) continue;
            var others = (own.Clickable ?? []).Select(Label).OfType<string>().Where(c => !labels.Contains(c, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
            off.Add($"{(panelCommand ? $"panel {i + 1}" : $"Panels[{i}]")} never names {string.Join(" or ", labels.Select(l => $"\"{l}\""))}" + (others.Count > 0 ? $" (its page also shows {string.Join(", ", others.Select(o => $"\"{o}\""))})" : ""));
        }

        // A new board's end: its last panel that is a walk's step (a closing image the person brought in is no step).
        (AssetDto Walk, int Step)? end = null;
        if (whole)
            for (var i = panels.Count - 1; i >= 0 && end is null; i--)
            {
                var (ok, found) = await StepOf(i);
                if (!ok) return unreadable;
                end = found;
            }

        // A walk that failed never reached the flow's end, said first: no label fixes that. Then the labels off the page, all of them at once.
        // Then a board that ends before its walk does, which leaves the goal out (the dates and the submit, in the review).
        if (end is { } failed && string.Equals(failed.Walk.Status, "failed", StringComparison.OrdinalIgnoreCase))
            return $"REHEARSAL_INCOMPLETE: the board's last panel is drawn from {failed.Walk.Id}, which stopped before its end ({Short(failed.Walk.LastError ?? "it failed")}). " +
                   "A storyboard shows the whole flow, up to what the person asked for: correct the steps, rehearse-walkthrough again until it is ready, then draw the board from that rehearsal's steps.";
        if (off.Count > 0)
            return $"LABEL_NOT_ON_PAGE: {string.Join("; ", off)}. A panel names, exactly as the page shows it, the label its step clicked or the label the next step clicks. " +
                   $"Write {(off.Count == 1 ? "that panel's" : "each one's")} {(panelCommand ? "Description or Dialogue" : "Shows or Words (Panels[n].Shows, Panels[n].Words)")} with the page's own label; when the person's word for it differs (they said \"Holiday\", the page says \"Floating Holiday\"), use the page's label and say which option it is.";
        if (end is not { } last) return null;
        // The walk's end is its last step that DOES something: a pause or a wait after it holds the same page, and scrolling shows more of it.
        var lastAction = last.Walk.Steps!.FindLastIndex(s => !string.IsNullOrWhiteSpace(s.FrameAssetId) && s.Kind is "click" or "type" or "navigate" or "upload");
        if (lastAction <= last.Step) return null;
        var left = last.Walk.Steps!.Skip(last.Step + 1).Where(s => s.Kind is "click" or "type" or "navigate" or "upload").Select(StepSays).Take(8).ToList();
        return $"BOARD_STOPS_SHORT: the board ends at step {last.Step + 1} of {last.Walk.Id}, and the walk goes on to step {lastAction + 1}" +
               (left.Count > 0 ? $" ({string.Join("; ", left)})" : "") +
               ". A storyboard shows the flow up to its goal: add panels for the steps after it, the last one showing the walk's last step - or, when the person wanted only part of the flow, rehearse only that part and draw from it.";
    }

    /// <summary>
    /// Whether the words name the label as a whole: "Pay" is not in "Payment", and "Sign in" is in "Sign-in". A label that begins or ends in a
    /// script written without spaces (Chinese, Japanese, Thai) is not held to a boundary on that side: its words run on.
    /// </summary>
    private static bool Names(string said, string label)
    {
        var plain = Plain(label);
        if (plain.Length == 0) return false;
        var before = Unspaced(plain[0]) ? "" : @"(?<![\p{L}\p{N}])";
        var after = Unspaced(plain[^1]) ? "" : @"(?![\p{L}\p{N}])";
        return System.Text.RegularExpressions.Regex.IsMatch(said, before + System.Text.RegularExpressions.Regex.Escape(plain) + after, System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    private static readonly System.Text.RegularExpressions.Regex UnspacedScript = new(@"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}\p{IsThai}\p{IsLao}\p{IsKhmer}\p{IsMyanmar}]", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static bool Unspaced(char c) => UnspacedScript.IsMatch(c.ToString());

    /// <summary>Words compared as read: lower case, curly quotes and dashes as plain ones, a hyphen or a slash as a space, "&amp;" as "and", spaces single.</summary>
    private static string Plain(string text) =>
        string.Join(' ', text.ToLowerInvariant().Replace("&", " and ").Replace("…", "...")
            .Replace('’', '\'').Replace('‘', '\'').Replace('“', '"').Replace('”', '"')
            .Replace('–', ' ').Replace('—', ' ').Replace('‐', ' ').Replace('‑', ' ').Replace('-', ' ').Replace('/', ' ')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>A label as a person reads it: trimmed, its spaces single; none when it holds no letter (a date's "14", an icon's "x").</summary>
    private static string? Label(string? text)
    {
        var label = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return label.Length is > 1 and <= 80 && label.Any(char.IsLetter) ? label : null;
    }

    private static string Short(string text)
    {
        var cut = text.IndexOf(". ", StringComparison.Ordinal);
        var first = cut > 0 ? text[..cut] : text;
        return first.Length > 200 ? first[..200] + "..." : first;
    }

    private static string StepSays(AssetStepDto s) => s.Kind switch
    {
        "click" => $"click \"{s.Text}\"",
        "type" => $"type in \"{s.Label ?? s.Text}\"",
        "navigate" => $"open {s.Url}",
        _ => s.Kind
    };
}
