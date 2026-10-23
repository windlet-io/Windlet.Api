using System.Threading.RateLimiting;

namespace Services;

/// <summary>
/// Wrong activation codes, per signed-in person (2026-10-07, Synion.Docs#23). A code names someone's pending registration, and a hit
/// would approve their agent into the account that guessed it. The odds are low (22^8 codes, each alive for 15 minutes), and this
/// keeps them low: five wrong codes in fifteen minutes, and the person's lookups and decisions are refused until the oldest of them
/// leaves the window. Counted in this host's memory, as the guest-read limits are; the code itself is never kept or logged.
/// </summary>
public sealed class WrongCodes : IDisposable
{
    public const int Limit = 5;

    private readonly PartitionedRateLimiter<string> _misses;

    /// <summary>The window the wrong codes are counted in: fifteen minutes; a test passes a shorter one.</summary>
    public TimeSpan Window { get; }

    public WrongCodes() : this(TimeSpan.FromMinutes(15)) { }

    public WrongCodes(TimeSpan window)
    {
        Window = window;
        // The partitioned limiter replenishes every person's window on its own timer (RateLimitPartition gives the partitions none of
        // their own), so a wrong code stops counting a window after it was made.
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
