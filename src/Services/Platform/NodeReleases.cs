using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Services.Platform;

/// <summary>
/// <see cref="INodeReleases"/> on the release stores of the two nodes windlet.io serves: Windlet.Node's
/// (<see cref="AppSettings.NodeReleasesUrl"/>) for contract 2, windlet-node's (<see cref="AppSettings.MemberReleasesUrl"/>) for a member on
/// contract 3. Each store's <c>latest</c>, the sha of the build its installer installs, is read at most once every <see cref="Fresh"/> and
/// within <see cref="Wait"/>. What it last read holds while the store does not answer; an answer that is not a sha is no build. Every
/// node's readings are answered from what is held here, so a store is read at the API's pace, never at the readings'.
/// </summary>
public sealed class NodeReleases(AppSettings settings, HttpClient client, TimeProvider clock, ILogger<NodeReleases> logger) : INodeReleases
{
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private readonly Store _node = new(settings.NodeReleasesUrl, "Windlet.Node", client, clock, logger);
    private readonly Store _member = new(settings.MemberReleasesUrl, "windlet-node", client, clock, logger);

    public Task<string?> TryGetWantedBuildAsync(int contract, CancellationToken cancellationToken = default) =>
        (contract >= NodeContract.Member ? _member : _node).TryGetAsync(cancellationToken);
}

internal sealed partial class Store(string? url, string name, HttpClient client, TimeProvider clock, ILogger logger)
{
    private const int MostBytes = 256;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _wanted;
    private DateTimeOffset _triedAt = DateTimeOffset.MinValue;

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex Sha();

    public async Task<string?> TryGetAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var fresh = NodeReleases.Fresh;
        var wait = NodeReleases.Wait;
        if (clock.GetUtcNow() - _triedAt < fresh) return _wanted;
        if (!await _gate.WaitAsync(0, cancellationToken)) return _wanted;
        try
        {
            _triedAt = clock.GetUtcNow();
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(wait);
            using var response = await client.GetAsync(url.TrimEnd('/') + "/latest", HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("{Name}'s latest release could not be read: {Status}; {Wanted} is held", name, (int)response.StatusCode, _wanted ?? "no build");
                return _wanted;
            }
            var body = await response.Content.ReadAsStringAsync(bounded.Token);
            var sha = body.Length <= MostBytes ? body.Trim() : string.Empty;
            if (!Sha().IsMatch(sha))
            {
                logger.LogWarning("{Name}'s latest release names no build; {Wanted} is held", name, _wanted ?? "no build");
                return _wanted;
            }
            return _wanted = sha;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("{Name}'s latest release could not be read: {Reason}; {Wanted} is held", name, ex.Message, _wanted ?? "no build");
            return _wanted;
        }
        finally
        {
            _gate.Release();
        }
    }
}
