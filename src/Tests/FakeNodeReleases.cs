using Windlet.Contracts;

namespace Windlet.Tests;

/// <summary>Windlet.Node's release store: the build a test names as the latest, none until it does.</summary>
public sealed class FakeNodeReleases : INodeReleases
{
    public string? Wanted { get; set; }

    public Task<string?> TryGetWantedBuildAsync(CancellationToken cancellationToken = default) => Task.FromResult(Wanted);
}
