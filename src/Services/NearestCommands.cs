namespace Services;

/// <summary>
/// What an agent meant by a command that does not exist (2026-10-16, Sudio.Docs#119): on sudio.io the director tried
/// compose-and-render, start-render and choose-music-from-library in a row, and "not found" named nothing real, so it guessed again.
/// The nearest real commands are named in the refusal: the most words in common, then the closest spelling.
/// </summary>
public static class NearestCommands
{
    /// <summary>Up to three real command names closest to <paramref name="asked"/>, best first; none when nothing is close.</summary>
    public static IReadOnlyList<string> Of(string asked, IEnumerable<string> commands)
    {
        // A name no command comes near in length is compared by its first 64 characters: the distance is a table of both lengths.
        if (asked.Length > 64) asked = asked[..64];
        var wanted = Words(asked).Where(w => !Filler.Contains(w)).ToArray();
        return commands
            .Select(c => (Name: c, Shared: Score(wanted, Words(c)), Distance: Distance(asked.ToLowerInvariant(), c)))
            .Where(c => c.Shared > 0 || c.Distance <= Math.Max(2, asked.Length / 4))
            .OrderByDescending(c => c.Shared).ThenBy(c => c.Distance).ThenBy(c => c.Name, StringComparer.Ordinal)
            .Take(3).Select(c => c.Name).ToList();
    }

    /// <summary>The refusal an agent reads: there is no such command, the nearest, and where what can be done is listed.</summary>
    public static string Refusal(string asked, IEnumerable<string> commands)
    {
        var nearest = Of(asked, commands);
        if (asked.Length > 64) asked = asked[..64] + "…";
        return $"There is no command '{asked}'."
               + (nearest.Count > 0 ? $" The nearest are {string.Join(", ", nearest)}." : string.Empty)
               + " GET /commands lists every command; on a production, get-production's actions say what can be done on it now."
               + " When nothing there does what the person asked, tell them so plainly: do not guess another name.";
    }

    /// <summary>Words that say little of what is meant: a generic verb counts half, a joining word nothing.</summary>
    private static readonly HashSet<string> Generic = ["start", "create", "make", "do", "run", "choose", "set", "get", "compose", "add", "new", "send", "put"];
    private static readonly HashSet<string> Filler = ["and", "the", "a", "an", "of", "from", "to", "with", "for", "in", "on"];

    /// <summary>
    /// How much a command says of what was asked: each word in common counts one (a generic verb a half), and one more half when it
    /// is the command's own verb, its first word (commands are named verb then noun: start-render meant render-production).
    /// </summary>
    private static double Score(string[] wanted, string[] command) =>
        command.Select((w, i) => wanted.Any(a => Similar(a, w)) ? (Generic.Contains(w) ? 0.5 : 1 + (i == 0 ? 0.5 : 0)) : 0).Sum();

    private static string[] Words(string name) => name.ToLowerInvariant().Split(['-', '_', ' ', '/'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Two words alike: the same, one the start of the other (render, renders), or one letter apart.</summary>
    private static bool Similar(string a, string b) =>
        a == b || (a.Length >= 4 && b.Length >= 4 && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal))) || (a.Length > 4 && Distance(a, b) <= 1);

    private static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Length, b.Length];
    }
}
