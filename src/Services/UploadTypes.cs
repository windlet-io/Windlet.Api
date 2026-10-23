namespace Services;

/// <summary>
/// What a person or an agent may upload, kind by kind (2026-10-16, Sudio.Docs#118): only what Sudio uses, so a file nothing reads
/// is never stored or served. The Composer holds the same table (Assets.AllowedContentTypes) and drops what is not in it; the edge
/// says so first, by name, with the fix. A render brought in (adopt-render) and a subtitle track (attach-captions) have their own.
/// </summary>
public static class UploadTypes
{
    /// <summary>The platform's ceiling for one file: the Composer's MAX_UPLOAD_BYTES. An account's own limit is never above it.</summary>
    public const long PlatformMaxBytes = 500L * 1024 * 1024;

    public static readonly IReadOnlyDictionary<string, string[]> ByKind = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["capture"] = ["video/mp4", "video/webm", "video/quicktime", "video/x-matroska"],
        ["clip"] = ["video/mp4", "video/webm", "video/quicktime", "video/x-matroska"],
        ["image"] = ["image/png", "image/jpeg", "image/webp"],
        ["audio"] = ["audio/mpeg", "audio/wav", "audio/mp4", "audio/x-m4a", "audio/ogg"],
        ["file"] = ["application/pdf", "text/plain", "text/markdown", "text/csv", "application/json", "application/vnd.ms-excel",
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                    "application/vnd.openxmlformats-officedocument.presentationml.presentation", "image/png", "image/jpeg"]
    };

    /// <summary>
    /// Why this file cannot be declared, or null: a kind that is not uploadable, a type Sudio does not use for it (naming the kind it
    /// would be, when it is one), a size over <paramref name="maxBytes"/>, a document without a name. <paramref name="label"/> names the
    /// file in the reason ("the file", or "Files[2] 'deck.key'").
    /// </summary>
    public static string? Refusal(string? kind, string? contentType, long bytes, string? fileName, long maxBytes, string label = "the file")
    {
        if (kind is null || !ByKind.TryGetValue(kind, out var types))
            return $"{Cap(label)}: Kind must be capture (a screen recording), image, audio, clip (a short video of your own) or file (a document).";
        var type = (contentType ?? string.Empty).Trim().ToLowerInvariant();
        if (!types.Contains(type))
        {
            var other = ByKind.FirstOrDefault(k => k.Value.Contains(type)).Key;
            return other is not null
                ? $"{Cap(label)}: {type} is not a {kind} type; it is uploaded as Kind {other} (asset://{other}/{{uuid}})."
                : $"{Cap(label)}: {(type.Length == 0 ? "no ContentType" : type)} is not a type Sudio uses. For {kind}: {string.Join(", ", types)}.";
        }
        if (bytes > maxBytes)
            return $"{Cap(label)} is {Mb(bytes)} MB: the most one file may be is {Mb(maxBytes)} MB{(maxBytes < PlatformMaxBytes ? " (the account's uploads setting maxFileMb; set-feature-setting raises it up to 500)" : string.Empty)}.";
        if (kind == "file" && string.IsNullOrWhiteSpace(fileName))
            return $"{Cap(label)}: a document needs its FileName (the name it is shown and saved under, e.g. 'brief.pdf').";
        if (kind == "file" && CleanName(fileName) is null)
            return $"{Cap(label)}: FileName '{fileName}' keeps nothing Sudio can save a file under (a name is kept in letters, digits, dots, dashes, underscores and spaces): give it one like 'brief.pdf'.";
        return null;
    }

    /// <summary>
    /// The name the Composer keeps (its Assets.FileName): the last path segment, every character but letters, digits, dot, dash,
    /// underscore and space made a dash, dots, dashes and spaces trimmed. Null when nothing is left: the Composer would drop the file.
    /// </summary>
    public static string? CleanName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var last = name.Replace('\\', '/').Split('/').Last();
        var kept = System.Text.RegularExpressions.Regex.Replace(last, "[^A-Za-z0-9._ -]+", "-").Trim(' ', '.', '-');
        return kept.Length == 0 ? null : kept;
    }

    /// <summary>A text the Composer cannot keep: a lone half of a surrogate pair (the whole description would be dropped).</summary>
    public static bool IsBroken(string? text)
    {
        if (text is null) return false;
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { i++; continue; }
            if (char.IsSurrogate(text[i])) return true;
        }
        return false;
    }

    private static string Mb(long bytes) => Math.Ceiling(bytes / 1048576.0).ToString(System.Globalization.CultureInfo.InvariantCulture);
    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
