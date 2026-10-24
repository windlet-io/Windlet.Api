namespace Windlet.Services.Platform;

/// <summary>
/// The bounded wait of a door that sent a command to Windlet.Accounting and answers only once its effect shows in the store:
/// the component applies it and the Synchroniser folds it a moment later. Polls until <c>landed</c> holds or the time is up.
/// </summary>
public static class Settle
{
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);

    /// <summary>True once <paramref name="landed"/> held; false when <paramref name="within"/> passed first.</summary>
    public static async Task<bool> UntilAsync(Func<Task<bool>> landed, TimeSpan within, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow + within;
        while (true)
        {
            if (await landed()) return true;
            if (DateTime.UtcNow >= until) return false;
            await Task.Delay(Poll, ct);
        }
    }
}

/// <summary>The platform behind the door could not take or confirm the command in time: a 503, never a verdict on the command.</summary>
public sealed class PlatformUnavailableException(string message) : Exception(message);
