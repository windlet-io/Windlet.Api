using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>An account's node.upgrades held for its nodes' readings (Windlet.Ui#34), and never held from a read its set-setting overtook.</summary>
[TestFixture]
public class NodeUpgradeModesTests
{
    [Test]
    public async Task A_read_in_flight_when_the_choice_is_forgotten_is_answered_but_not_held()
    {
        var accounting = new FakeAccounting();
        var modes = new NodeUpgradeModes(accounting, TimeProvider.System);
        var release = new TaskCompletionSource();
        accounting.SettingsAnswered = () => release.Task;

        var inFlight = modes.ModeAsync("acc-1");
        modes.Forget("acc-1");
        release.SetResult();
        Assert.That(await inFlight, Is.EqualTo("manual"));

        accounting.SettingsAnswered = null;
        var reads = accounting.SettingsReads;
        await modes.ModeAsync("acc-1");
        await modes.ModeAsync("acc-1");
        Assert.That(accounting.SettingsReads - reads, Is.EqualTo(1), "read again once, then held");
    }
}
