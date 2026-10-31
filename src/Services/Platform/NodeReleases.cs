using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Services.Platform;

/// <summary>
/// <see cref="INodeReleases"/> on Windlet.Node's release store (<see cref="AppSettings.NodeReleasesUrl"/>): its <c>latest</c>, the sha of the
/// build the installer installs, read at most once every <see cref="Fresh"/> and within <see cref="Wait"/>. What it last read holds while
/// the store does not answer; an answer that is not a sha is no build. Every node's readings are answered from what is held here, so
/// the store is read at the API's pace, never at the readings'.
/// </summary>
public sealed partial class NodeReleases(AppSettings settings, HttpClient client, TimeProvider clock, ILogger<NodeReleases> logger) : INodeReleases
{
    public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private const int MostBytes = 256;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _wanted;
    private DateTimeOffset _triedAt = DateTimeOffset.MinValue;

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex Sha();

    public async Task<string?> TryGetWantedBuildAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(settings.NodeReleasesUrl)) return null;
        if (clock.GetUtcNow() - _triedAt < Fresh) return _wanted;
        if (!await _gate.WaitAsync(0, cancellationToken)) return _wanted;
        try
        {
            _triedAt = clock.GetUtcNow();
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bounded.CancelAfter(Wait);
            using var response = await client.GetAsync(settings.NodeReleasesUrl.TrimEnd('/') + "/latest", HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Windlet.Node's latest release could not be read: {Status}; {Wanted} is held", (int)response.StatusCode, _wanted ?? "no build");
                return _wanted;
            }
            var body = await response.Content.ReadAsStringAsync(bounded.Token);
            var sha = body.Length <= MostBytes ? body.Trim() : string.Empty;
            if (!Sha().IsMatch(sha))
            {
                logger.LogWarning("Windlet.Node's latest release names no build; {Wanted} is held", _wanted ?? "no build");
                return _wanted;
            }
            return _wanted = sha;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Windlet.Node's latest release could not be read: {Reason}; {Wanted} is held", ex.Message, _wanted ?? "no build");
            return _wanted;
        }
        finally
        {
            _gate.Release();
        }
    }
}
