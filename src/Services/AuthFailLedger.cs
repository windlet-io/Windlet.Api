using System.Collections.Concurrent;

namespace Services;

/// <summary>
/// Refused credentials per address, behind the hosts' 401 throttles (the BaaS on every route, the Api host on its guest
/// surface): <c>permitLimit</c> refusals in a row inside the window block the address until the window ends. Kept in the
/// host's memory, and only for addresses that were refused: since the edge passes each client's own address
/// (Synion.Docs#4), every visitor is a different one.
///
/// Safe under concurrency: an entry is read and changed only under its own lock; every step takes the entry that is live in
/// the table at that moment, never one held across a request; an answer that is not a refusal never ends a block in force;
/// and the sweep marks what it evicts and removes only that exact entry, one sweep at a time and at most once per window,
/// so no request pays for the table's size.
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

    /// <summary>
    /// One answer the address got. A refusal counts towards the block; any other answer ends the run of refusals, unless a
    /// block is in force. True when this refusal is the one that blocks the address.
    /// </summary>
    public bool Record(string address, bool refused, DateTime now)
    {
        while (true)
        {
            Entry? entry;
            if (refused) entry = _entries.GetOrAdd(address, _ => new Entry { WindowStart = now });
            else if (!_entries.TryGetValue(address, out entry)) return false;
            lock (entry)
            {
                // Swept between the lookup and the lock: count on the entry that is live now.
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

    /// <summary>The addresses kept, and the sweeps run: for the tests.</summary>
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
