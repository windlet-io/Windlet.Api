using System.Security.Cryptography;

namespace Services;

/// <summary>
/// The short code a human types to approve an agent (RFC 8628 user_code). Eight symbols from an
/// alphabet with no vowels (no accidental words) and none of the glyphs that read as each other
/// (0/O, 1/I/L, 5/S, 8/B, 2/Z are resolved by dropping one of each pair), shown as XXXX-XXXX.
/// 24^8 ≈ 1.1e11 codes; with a 15-minute TTL and per-approver attempt throttling, guessing is not
/// a path. Uniqueness among LIVE pending registrations is the component's job at mint time.
/// </summary>
public static class UserCode
{
    public const string Alphabet = "CDFGHJKMNPQRTVWXY34679";
    public const int Length = 8;

    public static string Mint()
    {
        Span<char> chars = stackalloc char[Length];
        for (var i = 0; i < Length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return Format(new string(chars));
    }

    /// <summary>"cdfg-hjkm", "CDFGHJKM" and "CDFG HJKM" all normalise to "CDFGHJKM".</summary>
    public static string Normalize(string? raw) =>
        new((raw ?? string.Empty).ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    public static string Format(string normalized) =>
        normalized.Length == Length ? $"{normalized[..4]}-{normalized[4..]}" : normalized;

    public static bool IsValid(string? raw)
    {
        var n = Normalize(raw);
        return n.Length == Length && n.All(c => Alphabet.Contains(c));
    }
}
