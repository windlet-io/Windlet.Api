using Windlet.Contracts;

namespace Windlet.Tests;

/// <summary>The release stores, Windlet.Node's and windlet-node's: the build a test names as each one's latest, none until it does.</summary>
public sealed class FakeNodeReleases : INodeReleases
{
    public string? Wanted { get; set; }
    public string? MemberWanted { get; set; }

    public Task<string?> TryGetWantedBuildAsync(int contract, CancellationToken cancellationToken = default) =>
        Task.FromResult(contract >= Windlet.Services.Platform.NodeContract.Member ? MemberWanted : Wanted);
}
