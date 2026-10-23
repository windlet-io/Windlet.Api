using System.Security.Cryptography;
using System.Threading.RateLimiting;

namespace Windlet.Services;

/// <summary>
/// The short code a person types to approve an agent (RFC 8628 user_code). Eight symbols from an alphabet with no vowels and
/// none of the glyphs that read as each other, shown as XXXX-XXXX. 22^8 codes, alive fifteen minutes each, with wrong codes
/// counted per person: guessing is not a path.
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

/// <summary>
/// Wrong activation codes, per signed-in person. A code names someone's pending registration, and a hit would approve their
/// agent into the account that guessed it: five wrong codes in fifteen minutes, and the person's lookups and decisions are
/// refused until the oldest leaves the window. Counted in this host's memory; the code itself is never kept or logged.
/// </summary>
public sealed class WrongCodes : IDisposable
{
    public const int Limit = 5;

    private readonly PartitionedRateLimiter<string> _misses;

    public TimeSpan Window { get; }

    public WrongCodes() : this(TimeSpan.FromMinutes(15)) { }

    public WrongCodes(TimeSpan window)
    {
        Window = window;
        _misses = PartitionedRateLimiter.Create<string, string>(person =>
            RateLimitPartition.GetSlidingWindowLimiter(person, _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = Limit, Window = window, SegmentsPerWindow = 15, QueueLimit = 0
            }));
    }

    /// <summary>How long before the person may try again; null when they may try now.</summary>
    public TimeSpan? Wait(string person)
    {
        using var lease = _misses.AttemptAcquire(person.ToLowerInvariant(), 0);
        if (lease.IsAcquired) return null;
        return lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : Window;
    }

    /// <summary>Counts one wrong code against the person; answers how many they have had in the window.</summary>
    public int Miss(string person)
    {
        var key = person.ToLowerInvariant();
        using var lease = _misses.AttemptAcquire(key, 1);
        return Limit - (int)(_misses.GetStatistics(key)?.CurrentAvailablePermits ?? 0);
    }

    public void Dispose() => _misses.Dispose();
}
