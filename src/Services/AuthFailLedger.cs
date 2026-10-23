using System.Collections.Concurrent;

namespace Windlet.Services;

/// <summary>
/// Refused credentials per address, behind the host's 401 throttle: <c>permitLimit</c> refusals in a row inside the window
/// block the address until the window ends. Kept in the host's memory, and only for addresses that were refused.
///
/// Safe under concurrency: an entry is read and changed only under its own lock; every step takes the entry that is live in
/// the table at that moment; an answer that is not a refusal never ends a block in force; and the sweep marks what it evicts
/// and removes only that exact entry, one sweep at a time and at most once per window.
/// </summary>
public sealed class AuthFailLedger(int permitLimit, TimeSpan window, int sweepAbove = 4096)
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    private long _nextSweepTicks;
    private int _sweeping;

    /// <summary>How long the address stays blocked, or null when it may go on.</summary>
    public TimeSpan? BlockedFor(string address, DateTime now)
    {
        SweepIfDue(now);
        if (!_entries.TryGetValue(address, out var entry)) return null;
        lock (entry)
            return entry.BlockedUntil is { } until && until > now ? until - now : null;
    }

    /// <summary>One answer the address got. True when this refusal is the one that blocks the address.</summary>
    public bool Record(string address, bool refused, DateTime now)
    {
        while (true)
        {
            Entry? entry;
            if (refused) entry = _entries.GetOrAdd(address, _ => new Entry { WindowStart = now });
            else if (!_entries.TryGetValue(address, out entry)) return false;
            lock (entry)
            {
                if (entry.Evicted) continue;
                if (!refused)
                {
                    if (!Blocked(entry, now))
                    {
                        entry.FailCount = 0;
                        entry.BlockedUntil = null;
                    }
                    return false;
                }
                if (now - entry.WindowStart >= window)
                {
                    entry.WindowStart = now;
                    entry.FailCount = 0;
                    entry.BlockedUntil = null;
                }
                entry.FailCount++;
                if (entry.FailCount < permitLimit) return false;
                var already = Blocked(entry, now);
                entry.BlockedUntil = now + window;
                return !already;
            }
        }
    }

    internal int Count => _entries.Count;
    internal int Sweeps => Volatile.Read(ref _sweeps);
    private int _sweeps;

    private static bool Blocked(Entry entry, DateTime now) => entry.BlockedUntil is { } until && until > now;

    private void SweepIfDue(DateTime now)
    {
        if (now.Ticks < Interlocked.Read(ref _nextSweepTicks)) return;
        if (Interlocked.CompareExchange(ref _sweeping, 1, 0) != 0) return;
        try
        {
            Interlocked.Exchange(ref _nextSweepTicks, (now + window).Ticks);
            if (_entries.Count <= sweepAbove) return;
            Interlocked.Increment(ref _sweeps);
            foreach (var (address, entry) in _entries)
                lock (entry)
                    if (!Blocked(entry, now) && now - entry.WindowStart >= window)
                    {
                        entry.Evicted = true;
                        _entries.TryRemove(new KeyValuePair<string, Entry>(address, entry));
                    }
        }
        finally
        {
            Volatile.Write(ref _sweeping, 0);
        }
    }

    private sealed class Entry
    {
        public int FailCount;
        public DateTime WindowStart;
        public DateTime? BlockedUntil;
        public bool Evicted;
    }
}
