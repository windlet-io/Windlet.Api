namespace Windlet.Contracts;

/// <summary>
/// The build the platform wants a node on (Windlet.Ui#34), by the contract it speaks: the one its own releases name as their latest, a
/// commit's full sha (Windlet.Node's for contract 2, windlet-node's for a member on 3, Windlet.Ui#284). Null when it cannot be told (no releases configured, a release store that does not answer, an answer that is not a sha): a node is
/// then told no build, and keeps the one it runs.
/// </summary>
public interface INodeReleases
{
    Task<string?> TryGetWantedBuildAsync(int contract, CancellationToken cancellationToken = default);
}
