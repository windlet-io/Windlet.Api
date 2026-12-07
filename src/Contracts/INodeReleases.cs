namespace Windlet.Contracts;

/// <summary>
/// The build the platform wants every node on (Windlet.Ui#34): the one Windlet.Node's release names as its latest, a commit's full sha.
/// Null when it cannot be told (no releases configured, a release store that does not answer, an answer that is not a sha): a node is
/// then told no build, and keeps the one it runs.
/// </summary>
public interface INodeReleases
{
    Task<string?> TryGetWantedBuildAsync(CancellationToken cancellationToken = default);
}
