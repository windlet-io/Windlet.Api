using System.Collections.Concurrent;
using Windlet.Contracts;

namespace Windlet.Services.Platform;

/// <summary>
/// Each account's node.upgrades as its nodes' readings are answered with it (spec#134): read from the account's settings and held for
/// <see cref="Hold"/>, so the store is read at the accounts' pace, never at the readings'. A read that fails answers manual and is not
/// held; set-setting forgets what is held for its account, so its nodes are told the new choice at their next readings.
/// </summary>
public sealed class NodeUpgradeModes(IAccountStore accounts, TimeProvider clock)
{
    public static readonly TimeSpan Hold = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, (string Mode, DateTimeOffset ReadAt)> _held = new(StringComparer.Ordinal);

    public async Task<string> ModeAsync(string account)
    {
        if (_held.TryGetValue(account, out var held) && clock.GetUtcNow() - held.ReadAt < Hold) return held.Mode;
        var upgrades = TenantSettings.Find(TenantSettings.NodeUpgrades)!;
        if (await accounts.TryGetTenantSettingsAsync(account) is not (true, var set)) return TenantSettings.Manual;
        var mode = upgrades.ValueOf(set.FirstOrDefault(s => s.Name == upgrades.Name));
        _held[account] = (mode, clock.GetUtcNow());
        return mode;
    }

    public void Forget(string account) => _held.TryRemove(account, out _);
}
