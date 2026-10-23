namespace Windlet.Services;

/// <summary>
/// What an agent meant by a command that does not exist: the nearest real commands are named in the refusal (the most words
/// in common, then the closest spelling), so it does not guess another name.
/// </summary>
public static class NearestCommands
{
    public static IReadOnlyList<string> Of(string asked, IEnumerable<string> commands)
    {
        if (asked.Length > 64) asked = asked[..64];
        var wanted = Words(asked).Where(w => !Filler.Contains(w)).ToArray();
        return commands
            .Select(c => (Name: c, Shared: Score(wanted, Words(c)), Distance: Distance(asked.ToLowerInvariant(), c)))
            .Where(c => c.Shared > 0 || c.Distance <= Math.Max(2, asked.Length / 4))
            .OrderByDescending(c => c.Shared).ThenBy(c => c.Distance).ThenBy(c => c.Name, StringComparer.Ordinal)
            .Take(3).Select(c => c.Name).ToList();
    }

    public static string Refusal(string asked, IEnumerable<string> commands)
    {
        var nearest = Of(asked, commands);
        if (asked.Length > 64) asked = asked[..64] + "…";
        return $"There is no command '{asked}'."
               + (nearest.Count > 0 ? $" The nearest are {string.Join(", ", nearest)}." : string.Empty)
               + " GET /commands lists every command this credential may send."
               + " When nothing there does what the person asked, tell them so plainly: do not guess another name.";
    }

    private static readonly HashSet<string> Generic = ["start", "create", "make", "do", "run", "choose", "set", "get", "add", "new", "send", "put", "report"];
    private static readonly HashSet<string> Filler = ["and", "the", "a", "an", "of", "from", "to", "with", "for", "in", "on"];

    private static double Score(string[] wanted, string[] command) =>
        command.Select((w, i) => wanted.Any(a => Similar(a, w)) ? (Generic.Contains(w) ? 0.5 : 1 + (i == 0 ? 0.5 : 0)) : 0).Sum();

    private static string[] Words(string name) => name.ToLowerInvariant().Split(['-', '_', ' ', '/'], StringSplitOptions.RemoveEmptyEntries);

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
