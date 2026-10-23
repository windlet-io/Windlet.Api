using System.Text.Json;
using Contracts;

namespace Services.Queries;

/// <summary>
/// SUDIO'S MUSIC LIBRARY (2026-10-16, Sudio.Docs#120; the owner: "library too", tracks he picks). Beds a person may use without bringing
/// their own: each a file Sudio hosts on a public https address, so taking one is the import the person's own link would be
/// (import-asset, Kind audio) and then change-music, with nothing new to learn. The catalogue is a file shipped with the host
/// (music-library.json): what is in it, who made it and under which licence, is the owner's to choose.
/// </summary>
public static class MusicQueries
{
    public sealed record Track(string Id, string Name, string[] Moods, int Seconds, string Url, string? Credit, string License);
    private sealed record Catalogue(Track[] Tracks);

    /// <summary>The tracks in the catalogue at <paramref name="path"/>; none when it is missing or unreadable (the library is then empty, never an error).</summary>
    public static IReadOnlyList<Track> Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return [];
            var catalogue = JsonSerializer.Deserialize<Catalogue>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return (catalogue?.Tracks ?? []).Where(t => t is not null && !string.IsNullOrWhiteSpace(t.Id) && t.Url is { } url && url.StartsWith("https://", StringComparison.Ordinal))
                .Select(t => t with { Moods = t.Moods ?? [], Name = t.Name ?? t.Id, License = t.License ?? string.Empty }).ToList();
        }
        // A catalogue that cannot be read is an empty library, never a host that does not start.
        catch (Exception) { return []; }
    }

    public static void RegisterWith(QueryEndpoint endpoint, IReadOnlyList<Track> tracks)
    {
        endpoint.Register(new QueryRegistration(
            Schema: "list-music",
            Version: "1.0",
            Description: "Sudio's music library: beds a video may use when the person brings no music of their own, each with its moods and length. " +
                         "To use one: import-asset with its url as SourceUrl and Kind audio, wait for get-asset ready, then change-music with that asset. " +
                         "Mood narrows the list (e.g. piano, calm, upbeat).",
            ParametersSchema: """
                {
                  "description": "Sudio's music library. mood narrows it to the tracks with that mood.",
                  "parameters": { "type": "object", "properties": { "mood": { "type": "string", "maxLength": 40 } } },
                  "response": {
                    "type": "object",
                    "required": ["tracks", "says"],
                    "properties": {
                      "tracks": { "type": "array", "description": "Each { id, name, moods, seconds, url (import-asset's SourceUrl), credit, license }.", "items": { "type": "object" } },
                      "says":   { "type": "string", "description": "What to tell the person about the library as it stands." }
                    }
                  }
                }
                """,
            Execute: (_, parameters) =>
            {
                var mood = parameters.TryGetValue("mood", out var m) ? m?.Trim().ToLowerInvariant() : null;
                var found = tracks.Where(t => string.IsNullOrEmpty(mood) || t.Moods.Any(x => x.Contains(mood, StringComparison.OrdinalIgnoreCase))).ToList();
                var says = tracks.Count == 0
                    ? "Sudio's library has no tracks yet: the person gives the music (an audio file they attach, or a public link to one), or the video goes without."
                    : found.Count == 0
                        ? $"No track of the library has the mood '{mood}': offer the ones it has (list-music without mood), or the person's own music."
                        : "Offer the person these by name and mood; the one they pick is imported (import-asset, Kind audio, SourceUrl = its url) and then set with change-music.";
                return Task.FromResult(QueryResult.Ok(new
                {
                    tracks = found.Select(t => new { id = t.Id, name = t.Name, moods = t.Moods, seconds = t.Seconds, url = t.Url, credit = t.Credit, license = t.License }).ToArray(),
                    says
                }));
            }));
    }
}
