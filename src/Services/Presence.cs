using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Contracts;
using Contracts.Model;
using Microsoft.Extensions.Logging;

namespace Services;

/// <summary>One person on one view of an account (Synion.Docs#99), as the Synchroniser's hub holds it: ids only.</summary>
/// <param name="Kind">page (their page shows it) | agent (their agent's calls touch it).</param>
public sealed record PresenceSeen(string PersonId, string Kind, string? ProjectId, string? ProductionId, string? Tab, DateTime Since, DateTime LastSeen);

/// <summary>
/// Who is on which view of an account, now (Synion.Docs#99). The leases live in the Synchroniser's hub, never in the store: the
/// pages renew theirs over the hub, and an agent's calls renew its own through <see cref="Agent"/>.
/// </summary>
public interface IPresence
{
    /// <summary>Who is on the account now, or null when the hub could not be asked.</summary>
    Task<IReadOnlyList<PresenceSeen>?> ReadAsync(string tenantId, CancellationToken ct = default);

    /// <summary>A person's agent called on the account, about this project or production: its lease is renewed. Never waits, never fails the call.</summary>
    void Agent(string tenantId, string personId, string? projectId, string? productionId);
}

/// <summary>The hub's internal presence endpoints, with the platform's key; never routed by the public ingress.</summary>
public sealed class HttpPresence(IHttpClientFactory http, AppSettings settings, IDataReader reader, ILogger<HttpPresence> logger) : IPresence
{
    public const string ClientName = "presence";

    /// <summary>An agent's lease lasts two minutes at the hub: its calls renew it at most this often, unless it moved.</summary>
    private static readonly TimeSpan Renewal = TimeSpan.FromSeconds(30);

    /// <summary>Past this many agents told, the ones whose lease has surely lapsed at the hub are forgotten here.</summary>
    private const int Remembered = 512;

    private readonly ConcurrentDictionary<string, (string? Project, string? Production, DateTime At)> _told = new(StringComparer.Ordinal);

    private bool Off => string.IsNullOrWhiteSpace(settings.SynchroniserUrl) || string.IsNullOrWhiteSpace(settings.PlatformApiKey);

    public async Task<IReadOnlyList<PresenceSeen>?> ReadAsync(string tenantId, CancellationToken ct = default)
    {
        if (Off) return [];
        try
        {
            using var request = Request(HttpMethod.Get, $"internal/presence/{Uri.EscapeDataString(tenantId)}");
            using var response = await http.CreateClient(ClientName).SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Presence: the hub answered {Status} for {TenantId}", (int)response.StatusCode, tenantId);
                return null;
            }
            var body = await response.Content.ReadFromJsonAsync<HubAnswer>(JsonSerializerOptions.Web, ct);
            return body?.Leases ?? [];
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // An address that is no URL, a body that is no JSON, a hub that does not answer: who is here is unread, never a 500.
            logger.LogWarning("Presence: the hub could not be asked for {TenantId}: {Reason}", tenantId, e.GetBaseException().Message);
            return null;
        }
    }

    public void Agent(string tenantId, string personId, string? projectId, string? productionId)
    {
        if (Off) return;
        var now = DateTime.UtcNow;
        var key = $"{personId}:{tenantId}";
        // A call that names no place (a list of projects, the profile) keeps the agent where it was: it only renews.
        var placeless = projectId is null && productionId is null;
        var known = _told.TryGetValue(key, out var last);
        // A production is always in the same project, so the same production is the same place whether or not the call named it.
        if (known && now - last.At < Renewal && (placeless || (last.Production == productionId && (productionId is not null || last.Project == projectId)))) return;
        _told[key] = placeless && known ? last with { At = now } : (projectId, productionId, now);
        if (_told.Count > Remembered)
            foreach (var (k, v) in _told)
                if (now - v.At > TimeSpan.FromMinutes(2)) _told.TryRemove(k, out _);

        _ = Task.Run(async () =>
        {
            try
            {
                // A production names its project: the agent is on both, as a page on the production is.
                var project = projectId;
                if (project is null && productionId is not null)
                {
                    var (read, production) = await reader.TryGetProductionAsync(tenantId, productionId);
                    project = read && production is { ProjectId.Length: > 0 } ? production.ProjectId : null;
                }
                using var request = Request(HttpMethod.Post, "internal/presence/agent");
                request.Content = JsonContent.Create(new { tenantId, personId, projectId = project, productionId });
                using var response = await http.CreateClient(ClientName).SendAsync(request);
                if (!response.IsSuccessStatusCode) logger.LogWarning("Presence: the hub answered {Status} to an agent's call on {TenantId}", (int)response.StatusCode, tenantId);
            }
            catch (Exception e)
            {
                logger.LogWarning("Presence: an agent's call on {TenantId} could not be told: {Reason}", tenantId, e.GetBaseException().Message);
            }
        });
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, new Uri($"{settings.SynchroniserUrl.TrimEnd('/')}/{path}", UriKind.Absolute));
        request.Headers.Add("X-Api-Key", settings.PlatformApiKey);
        return request;
    }

    private sealed record HubAnswer(List<PresenceSeen>? Leases);
}
