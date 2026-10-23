using Contracts.Model.Composing;

namespace Services;

/// <summary>
/// THE STUDIO'S STATUS (2026-10-21, Sudio.Docs#132): what the public /status page says of each part of the studio a person
/// waits on, read from the work itself rather than from a probe of a pod. A part is delayed when the oldest job of its kind
/// still waiting began longer ago than that kind usually takes; a job waiting for more than six hours is a stuck job of its
/// own, never the studio being slow now, so the window looks back six hours. A file a person uploads or imports waits on them,
/// not on the studio, and is not read. Nothing about any account is said: counts only.
/// </summary>
public static class StatusReport
{
    /// <summary>How far back a waiting job counts: past it, one stuck job would say "delayed" for ever.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(6);

    /// <summary>Each part a person waits on, the asset kinds it makes, and how long a job of it may wait before the part is late.</summary>
    private static readonly (string Id, string Name, string[] Kinds, TimeSpan Late)[] Parts =
    [
        ("recording", "Recording", ["capture", "rehearsal"], TimeSpan.FromMinutes(20)),
        ("voice", "Voice", ["narration"], TimeSpan.FromMinutes(15)),
        ("rendering", "Rendering", ["render"], TimeSpan.FromMinutes(30)),
        // A board's drawing time grows with its panels: about five minutes a panel at worst on the GPU, up to 36 by default.
        ("storyboards", "Storyboards", ["storyboard"], TimeSpan.FromHours(3)),
        ("films", "Films", ["film"], TimeSpan.FromHours(3)),
        ("transcripts", "Transcripts", ["transcript"], TimeSpan.FromMinutes(30))
    ];

    public sealed record Part(string Id, string Name, string State, string Says);

    /// <summary>The parts' states from the work in flight; when the work could not be read, every part is unknown and the studio degraded.</summary>
    public static (string Studio, string StudioSays, Part[] Parts) Build(bool read, IReadOnlyCollection<WorkInFlight> work, DateTime nowUtc)
    {
        if (!read)
            return ("degraded", "The studio's records could not be read just now, so the parts below cannot be checked.",
                Parts.Select(p => new Part(p.Id, p.Name, "unknown", "Cannot be checked just now.")).ToArray());

        var parts = Parts.Select(p =>
        {
            var mine = work.Where(w => p.Kinds.Contains(w.Kind, StringComparer.OrdinalIgnoreCase)).ToList();
            var finished = mine.Sum(w => w.ReadyLastHour);
            var oldest = mine.Where(w => w.OldestPendingAt is not null).Select(w => w.OldestPendingAt!.Value).DefaultIfEmpty().Min();
            var waited = oldest == default ? TimeSpan.Zero : nowUtc - oldest;
            if (waited > p.Late)
                return new Part(p.Id, p.Name, "delayed",
                    $"Slower than usual: the oldest job waiting began {Minutes(waited)} ago, where it usually takes under {Minutes(p.Late)}.");
            var waiting = mine.Sum(w => w.Pending);
            return new Part(p.Id, p.Name, "operational",
                finished > 0 ? $"{finished} finished in the last hour{(waiting > 0 ? $", {waiting} in progress" : "")}." :
                waiting > 0 ? $"{waiting} in progress." : "Nothing waiting.");
        }).ToArray();
        return ("operational", "The studio is answering.", parts);
    }

    private static string Minutes(TimeSpan t) => t.TotalMinutes < 90 ? $"{Math.Max(1, (int)Math.Round(t.TotalMinutes))} minutes" : $"{Math.Round(t.TotalHours, 1)} hours";
}
