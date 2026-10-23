using Services;

namespace Tests;

/// <summary>
/// The refused-credentials ledger behind both hosts' 401 throttles (Synion.Docs#4, Copilot's review of Synion.Api#70):
/// the rule, a success landing after a block, the sweep's cadence and what it may evict, and many callers at once.
/// </summary>
[TestFixture]
public class AuthFailLedgerTests
{
    private static readonly DateTime T0 = new(2026, 10, 7, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    [Test]
    public void Refusals_in_a_row_block_the_address_for_the_window_and_another_answer_ends_the_run()
    {
        var ledger = new AuthFailLedger(3, Window);
        Assert.That(ledger.Record("a", refused: true, T0), Is.False);
        Assert.That(ledger.Record("a", refused: true, T0), Is.False);
        Assert.That(ledger.Record("a", refused: false, T0), Is.False, "a success ends the run of refusals");
        Assert.That(ledger.Record("a", refused: true, T0), Is.False);
        Assert.That(ledger.Record("a", refused: true, T0), Is.False);
        Assert.That(ledger.BlockedFor("a", T0), Is.Null);
        Assert.That(ledger.Record("a", refused: true, T0), Is.True, "the third in a row blocks");
        Assert.That(ledger.BlockedFor("a", T0.AddSeconds(10)), Is.EqualTo(TimeSpan.FromSeconds(50)));
        Assert.That(ledger.BlockedFor("b", T0), Is.Null, "another address goes on");
        Assert.That(ledger.BlockedFor("a", T0.AddSeconds(61)), Is.Null, "the block ends with its window");
    }

    [Test]
    public void A_success_that_lands_after_concurrent_refusals_blocked_the_address_does_not_end_the_block()
    {
        var ledger = new AuthFailLedger(2, Window);
        // A valid read passed the check; while it ran, two refusals blocked the address; then the read answers 200.
        ledger.Record("a", refused: true, T0);
        Assert.That(ledger.Record("a", refused: true, T0.AddSeconds(1)), Is.True);
        Assert.That(ledger.Record("a", refused: false, T0.AddSeconds(2)), Is.False);
        Assert.That(ledger.BlockedFor("a", T0.AddSeconds(3)), Is.Not.Null, "the block stays until its window ends");
    }

    [Test]
    public void Only_refused_addresses_are_kept_and_the_sweep_runs_once_a_window_and_never_evicts_a_live_or_blocked_address()
    {
        var ledger = new AuthFailLedger(2, Window, sweepAbove: 2);
        foreach (var ok in Enumerable.Range(0, 50)) ledger.Record($"ok-{ok}", refused: false, T0);
        Assert.That(ledger.Count, Is.Zero, "a success never takes a place in the table");

        foreach (var n in Enumerable.Range(1, 3)) ledger.Record($"stale-{n}", refused: true, T0);
        foreach (var i in Enumerable.Range(0, 1000)) ledger.BlockedFor("x", T0.AddSeconds(5));
        Assert.That((ledger.Sweeps, ledger.Count), Is.EqualTo((1, 3)), "a thousand lookups in one window sweep once, and nothing was due");

        ledger.Record("blocked", refused: true, T0.AddSeconds(50));
        Assert.That(ledger.Record("blocked", refused: true, T0.AddSeconds(50)), Is.True);
        ledger.Record("live", refused: true, T0.AddSeconds(50));
        ledger.BlockedFor("x", T0.AddSeconds(64));
        Assert.That(ledger.Sweeps, Is.EqualTo(1), "the next sweep waits for the window to pass");

        // A window after the first sweep: the stale runs go; the block in force and the open run stay.
        Assert.That(ledger.BlockedFor("blocked", T0.AddSeconds(66)), Is.Not.Null);
        Assert.That((ledger.Sweeps, ledger.Count), Is.EqualTo((2, 2)), "only the stale addresses were evicted");
    }

    [Test]
    public void After_its_entry_is_swept_an_address_counts_its_refusals_from_one_and_blocks_exactly_at_the_limit()
    {
        var ledger = new AuthFailLedger(3, Window, sweepAbove: 0);
        ledger.Record("a", refused: true, T0);
        ledger.Record("a", refused: true, T0);
        Assert.That(ledger.BlockedFor("a", T0.AddSeconds(61)), Is.Null);
        Assert.That(ledger.Count, Is.Zero, "the stale run was swept");
        var later = T0.AddSeconds(62);
        Assert.That(ledger.Record("a", refused: true, later), Is.False);
        Assert.That(ledger.Record("a", refused: true, later), Is.False);
        Assert.That(ledger.Record("a", refused: true, later), Is.True, "no refusal went to an evicted entry");
    }

    [Test]
    public void Refusals_racing_the_sweep_that_evicts_their_stale_entries_block_every_address_exactly_once()
    {
        const int addresses = 200, limit = 5;
        var ledger = new AuthFailLedger(limit, Window, sweepAbove: 0);
        // Each address was refused once, long ago: its entry is stale, and the first lookup's sweep evicts it while the
        // refusals below are landing on it, before it, or after it.
        foreach (var a in Enumerable.Range(0, addresses)) ledger.Record($"a-{a}", refused: true, T0.AddMinutes(-10));
        var blocks = new int[addresses];
        Parallel.For(0, addresses * limit, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var a = i % addresses;
            ledger.BlockedFor($"a-{(a * 7) % addresses}", T0);
            if (ledger.Record($"a-{a}", refused: true, T0)) Interlocked.Increment(ref blocks[a]);
        });
        Assert.That(ledger.Sweeps, Is.EqualTo(1));
        Assert.That(blocks, Is.All.EqualTo(1), "each address was blocked once: on its fifth refusal, none lost to an evicted entry");
        Assert.That(Enumerable.Range(0, addresses).All(a => ledger.BlockedFor($"a-{a}", T0) is not null), Is.True);
    }
}
