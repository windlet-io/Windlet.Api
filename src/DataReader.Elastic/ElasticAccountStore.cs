using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.QueryDsl;
using Elastic.Transport;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.DataReader.Elastic;

/// <summary>
/// The accounts and the registrations in the index Windlet.Synchroniser keeps (its README, "What Windlet.Api's data reader
/// queries"): ONE index every account shares, each document stored under <c>{partition}:{id}</c>, an account in its own
/// partition, a registration in the platform's. A GET checks the document's type after the fetch; a search filters on
/// <c>docType.keyword</c> (and <c>partition.keyword</c> where it is held to one). A registration id is a secret until claimed:
/// no log line names one.
/// </summary>
public sealed class ElasticAccountStore(AppSettings settings, ILogger<ElasticAccountStore> logger) : IAccountStore
{
    private ElasticsearchClient? _client;
    private ElasticsearchClient Client => _client ??= Create(settings);

    /// <summary>Over a client the caller made: the tests' over a fake Elasticsearch.</summary>
    internal ElasticAccountStore(AppSettings settings, ILogger<ElasticAccountStore> logger, ElasticsearchClient client) : this(settings, logger) => _client = client;

    private string Index => settings.PlatformElasticSearchIndex;

    /// <summary>The telemetry store's client: its own link and user, or the read models' store's while it has none of its own.</summary>
    internal static ElasticsearchClient CreateTelemetry(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.TelemetryElastic_Link)) return Create(settings);
        var config = new ElasticsearchClientSettings(new Uri(settings.TelemetryElastic_Link))
            .ServerCertificateValidationCallback((_, _, _, _) => true);
        if (!string.IsNullOrEmpty(settings.TelemetryElasticUsername))
            config = config.Authentication(new BasicAuthentication(settings.TelemetryElasticUsername, settings.TelemetryElasticPassword));
        return new ElasticsearchClient(config);
    }

    /// <summary>The cluster's Elasticsearch presents a private CA; the Synchroniser accepts it the same way.</summary>
    internal static ElasticsearchClient Create(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ElasticSearch_Link))
            throw new InvalidOperationException("ElasticSearch_Link is not set: the accounts cannot be read.");
        var config = new ElasticsearchClientSettings(new Uri(settings.ElasticSearch_Link))
            .ServerCertificateValidationCallback((_, _, _, _) => true);
        if (!string.IsNullOrEmpty(settings.ElasticSearchUsername))
            config = config.Authentication(new BasicAuthentication(settings.ElasticSearchUsername, settings.ElasticSearchPassword));
        return new ElasticsearchClient(config);
    }

    public async Task<(bool Success, Account? Account)> TryGetAccountAsync(string tenantId)
    {
        var (read, doc) = await GetAsync($"{tenantId}:{tenantId}", DocTypes.Account, "account");
        return (read, doc is null ? null : ToAccount(doc));
    }

    public async Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash)
    {
        try
        {
            var response = await Client.SearchAsync<PlatformDocument>(s => s
                .Indices(Index)
                .IgnoreUnavailable(true)
                .Size(2)
                .Query(q => q.Bool(b => b
                    .Filter(
                        f => f.Term(t => t.Field("docType.keyword").Value(DocTypes.Account)),
                        f => f.Term(t => t.Field("keyHash.keyword").Value(apiKeyHash)))
                    .MustNot(m => m.Exists(e => e.Field("closedAt"))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
                logger.LogError("The key lookup failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var tenants = response.Hits.Select(h => h.Source?.Partition ?? h.Source?.Id).OfType<string>().Where(t => t.Length > 0).Distinct().ToList();
            if (tenants.Count != 1) return (true, null);
            // The search lags a refresh behind the GET: confirmed the way authentication confirms a key, on the account itself.
            var (read, account) = await TryGetAccountAsync(tenants[0]);
            if (!read) return (false, null);
            return (true, account is not null && account.OpensWith(apiKeyHash) ? tenants[0] : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The key lookup failed");
            return (false, null);
        }
    }

    public async Task<(bool Success, Registration? Registration)> TryGetRegistrationAsync(string registrationId)
    {
        var (read, doc) = await GetAsync($"{settings.PlatformTenantId}:{registrationId}", DocTypes.Registration, "registration");
        return (read, doc is null ? null : ToRegistration(doc));
    }

    public async Task<(bool Success, Registration? Registration)> TryGetPendingRegistrationByUserCodeAsync(string normalizedUserCode)
    {
        try
        {
            // Accounting keeps the code normalised; the formatted spelling is asked too, so a fold that kept it as shown still matches.
            var codes = new FieldValue[] { normalizedUserCode, normalizedUserCode.Length == 8 ? $"{normalizedUserCode[..4]}-{normalizedUserCode[4..]}" : normalizedUserCode };
            var response = await Client.SearchAsync<PlatformDocument>(s => s
                .Indices(Index)
                .IgnoreUnavailable(true)
                .Size(5)
                .Query(q => q.Bool(b => b.Filter(
                    f => f.Term(t => t.Field("partition.keyword").Value(settings.PlatformTenantId)),
                    f => f.Term(t => t.Field("docType.keyword").Value(DocTypes.Registration)),
                    f => f.Term(t => t.Field("status.keyword").Value(RegistrationStatus.Pending)),
                    f => f.Terms(t => t.Field("userCode.keyword").Terms(new TermsQueryField(codes)))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
                logger.LogError("The registration lookup by code failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var now = DateTime.UtcNow;
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().Select(ToRegistration)
                .FirstOrDefault(r => r.EffectiveStatus(now) == RegistrationStatus.Pending));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The registration lookup by code failed");
            return (false, null);
        }
    }

    /// <summary>One document by its stored id, of the type asked for. A 404 (no document, no index) is the only honest not-found.</summary>
    private async Task<(bool Success, PlatformDocument? Doc)> GetAsync(string storedId, string docType, string what)
    {
        try
        {
            var response = await Client.GetAsync<PlatformDocument>(storedId, g => g.Index(Index));
            if (!response.IsValidResponse && response.ApiCallDetails?.HttpStatusCode != 404)
            {
                logger.LogError("The {What} read failed: {Status}", what, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = response.Found ? response.Source : null;
            return (true, doc is not null && doc.DocType == docType ? doc : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The {What} read failed", what);
            return (false, null);
        }
    }

    internal static Account ToAccount(PlatformDocument d) => new()
    {
        Id = d.Partition ?? d.Id,
        Email = d.Email,
        CreatedAt = d.CreatedAt ?? default,
        ClosedAt = d.ClosedAt,
        KeyHash = d.KeyHash is { Length: > 0 } ? d.KeyHash : null,
        KeyLabel = d.KeyLabel ?? string.Empty,
        KeyCreatedAt = d.KeyCreatedAt,
        ChangedAt = d.Applies
    };

    internal static Registration ToRegistration(PlatformDocument d) => new()
    {
        Id = d.Id,
        Status = d.Status ?? RegistrationStatus.Pending,
        UserCode = d.UserCode ?? string.Empty,
        AgentLabel = d.AgentLabel ?? string.Empty,
        Connection = d.Connection is { Length: > 0 } ? d.Connection : null,
        CredentialLifetime = d.CredentialLifetime == "session" ? "session" : "durable",
        CreatedAt = d.CreatedAt ?? default,
        ExpiresAt = d.ExpiresAt ?? default,
        TenantId = d.TenantId,
        ApprovedAt = d.ApprovedAt,
        DeniedAt = d.DeniedAt,
        ClaimedAt = d.ClaimedAt
    };
}
