using Windlet.Contracts;

namespace Windlet.Services.Platform;

/// <summary>
/// Each account's node.upgrades as its nodes' readings are answered with it (Windlet.Ui#34): read from the account's settings and held for
/// <see cref="Hold"/>, so the store is read at the accounts' pace, never at the readings'. A read that fails answers manual and is not
/// held; set-setting forgets what is held for its account, so its nodes are told the new choice at their next readings, and a read
/// that was in flight when it forgot is answered but not held, since it may have read the choice before.
/// </summary>
public sealed class NodeUpgradeModes(IAccountStore accounts, TimeProvider clock)
{
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private readonly Dictionary<string, (string Mode, DateTimeOffset ReadAt)> _held = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _forgotten = new(StringComparer.Ordinal);

    public async Task<string> ModeAsync(string account)
    {
        long forgotten;
        lock (_gate)
        {
            if (_held.TryGetValue(account, out var held) && clock.GetUtcNow() - held.ReadAt < Hold) return held.Mode;
            forgotten = _forgotten.GetValueOrDefault(account);
        }
        var upgrades = TenantSettings.Find(TenantSettings.NodeUpgrades)!;
        if (await accounts.TryGetTenantSettingsAsync(account) is not (true, var set)) return TenantSettings.Manual;
        var mode = upgrades.ValueOf(set.FirstOrDefault(s => s.Name == upgrades.Name));
        lock (_gate)
            if (_forgotten.GetValueOrDefault(account) == forgotten) _held[account] = (mode, clock.GetUtcNow());
        return mode;
    }

    public void Forget(string account)
    {
        lock (_gate)
        {
            _held.Remove(account);
            _forgotten[account] = _forgotten.GetValueOrDefault(account) + 1;
        }
    }
}
