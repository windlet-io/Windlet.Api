using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;
using Contracts.Model.Composing;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Aggregations;
using Elastic.Clients.Elasticsearch.QueryDsl;
using Microsoft.Extensions.Logging;

namespace DataReader.Elastic;

/// <summary>
/// Reads the platform read model: ONE index per tenant (<c>{tenantId}-{index}</c>) holding every entity, partitioned by
/// <c>docType</c> — searches filter on it, GETs check it after the fetch (an id of another kind is "not found"). The index
/// prefix IS the tenant boundary, so a document id can never be looked up outside the partition the caller was
/// authenticated for; registrations live in the platform tenant's partition.
/// </summary>
public class ElasticDataReader(AppSettings settings, ILogger<ElasticDataReader> logger) : IDataReader
{
    /// <summary>The two docTypes of a support thread, as the projector writes them.</summary>
    private static class SupportDocTypes
    {
        public const string Feedback = "Feedback";
        public const string SupportReply = "SupportReply";
    }

    private ElasticsearchClient? _client;
    private ElasticsearchClient Client => _client ??= ElasticClientFactory.Create(settings, logger);

    private static string IndexName(string tenantId, string suffix)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
            throw new ArgumentException($"A tenant id is required to resolve the '{suffix}' index — refusing to read the un-prefixed index.", nameof(tenantId));
        return $"{tenantId}-{suffix}";
    }

    private string Index(string tenantId) => IndexName(tenantId.ToLowerInvariant(), settings.PlatformElasticSearchIndex);
    private string RegistrationsIndex => IndexName(settings.PlatformTenantId, settings.PlatformElasticSearchIndex);
    /// <summary>A GET by id lands on whatever document carries that id: only the entity the caller asked for counts (partition by docType, in C#, after the fetch).</summary>
    private static T? OfType<T>(T? doc, string docType, Func<T, string> docTypeOf) where T : class => doc is not null && docTypeOf(doc) == docType ? doc : null;

    public async Task<(bool Success, UserProfile? Profile)> TryGetUserProfileAsync(string tenantId)
    {
        try
        {
            var response = await Client.GetAsync<UserProfile>(tenantId, d => d.Index(Index(tenantId)));
            // The client does not throw on a connection failure — it answers an invalid response with
            // Found=false. That is "the store could not answer", never "no such tenant": a 404 (missing
            // doc or index) is the only honest not-found.
            if (!response.IsValidResponse && response.ApiCallDetails?.HttpStatusCode != 404)
            {
                logger.LogError("Profile read failed for tenant {TenantId}: {Debug}", tenantId, response.DebugInformation);
                return (false, null);
            }
            return (true, OfType(response.Found ? response.Source : null, "UserProfile", p => p.DocType));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetUserProfileAsync), tenantId);
            return (false, null);
        }
    }

    public async Task<bool> TryValidateApiKeyAsync(string tenantId, string apiKeyHash)
    {
        try
        {
            var (success, profile) = await TryGetUserProfileAsync(tenantId);
            return success && profile is not null && profile.OpensWith(apiKeyHash);   // never a closed account's key
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryValidateApiKeyAsync), tenantId);
            return false;
        }
    }

    public async Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash)
    {
        try
        {
            // Every account's profile lives in its own partition, under its tenant id, as the UserProfile docType. The hash
            // is one lowercase hex token, so a term query matches it mapped as keyword or as text - both are asked.
            async Task<List<string>?> IdsAsync()
            {
                var response = await Client.SearchAsync<UserProfile>(s => s
                    .Indices($"*-{settings.PlatformElasticSearchIndex}")
                    .IgnoreUnavailable(true)   // one closed partition must not hide the key's account
                    .Size(2)
                    .Query(q => q.Bool(b => b
                        .Must(m => m.Term(t => t.Field("docType.keyword").Value("UserProfile")))
                        .Should(
                            sh => sh.Term(t => t.Field("hash.keyword").Value(apiKeyHash)),
                            sh => sh.Term(t => t.Field("hash").Value(apiKeyHash)))
                        .MinimumShouldMatch(1))));
                if (!response.IsValidResponse)
                {
                    logger.LogError("Key lookup failed: {Debug}", response.DebugInformation);
                    return null;
                }
                return response.Hits.Select(h => h.Id).OfType<string>().Where(id => id.Length > 0).Distinct().ToList();
            }
            // One search, no retry: this is every account-key lookup on /mcp and the tenants root, so an unknown key must
            // stay cheap. The search lags one refresh (~1 s) behind the GET; the token endpoint waits for it at issuance
            // (BestAuthController.WaitForKeyAsync), the one moment a real key can be that fresh.
            var ids = await IdsAsync();
            if (ids is null) return (false, null);
            if (ids.Count != 1)
                return (true, null);   // no account, or several: nothing to say
            // Confirmed the way authentication confirms a key, by reading that account's profile, so the answer is never a
            // guess; a read that fails is a failed lookup (503), never a verdict on the key.
            var (read, profile) = await TryGetUserProfileAsync(ids[0]);
            if (!read)
                return (false, null);
            return (true, profile is not null && profile.OpensWith(apiKeyHash) ? ids[0] : null);   // a closed account opens to no key
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryFindTenantByApiKeyHashAsync));
            return (false, null);
        }
    }

    // ── projects and assets ──────────────────────────────────────────────────

    public async Task<(bool Success, ProjectDto[] Projects)> TryGetProjectsAsync(string tenantId, string status, int size)
    {
        try
        {
            var response = await Client.SearchAsync<ProjectDto>(s => s
                .Indices(Index(tenantId))
                .Size(size)
                .Sort(so => so.Field("startedAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value("Project")),
                    // Projects written before 2026-09-09 read "draft" where today's read "active": one and the same state.
                    m => { if (status == "active") m.Terms(t => t.Field("status.keyword").Terms(new TermsQueryField(new FieldValue[] { "active", "draft" }))); else m.Term(t => t.Field("status.keyword").Value(status)); }))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Projects read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetProjectsAsync), tenantId);
            return (false, []);
        }
    }

    public async Task<(bool Success, ProjectDto? Project)> TryGetProjectAsync(string tenantId, string projectId)
    {
        try
        {
            var response = await Client.GetAsync<ProjectDto>(projectId, d => d.Index(Index(tenantId)));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Project read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = OfType(response.Found ? response.Source : null, "Project", p => p.DocType);
            if (doc is not null && !string.IsNullOrWhiteSpace(doc.TenantId) && !string.Equals(doc.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogError("Project {Id} in index of tenant {TenantId} names another tenant — refusing to serve it", projectId, tenantId);
                return (true, null);
            }
            return (true, doc);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetProjectAsync), tenantId);
            return (false, null);
        }
    }

    public async Task<(bool Success, ProductionDto[] Productions)> TryGetProductionsAsync(string tenantId, string? projectId, int size, string? status = null, string? language = null, string? audience = null, string? client = null)
    {
        try
        {
            var must = new List<Action<QueryDescriptor<ProductionDto>>> { m => m.Term(t => t.Field("docType.keyword").Value("Production")) };
            if (projectId is not null) must.Add(m => m.Term(t => t.Field("projectId.keyword").Value(projectId)));
            // What a video varies (start-production.Variant, 2026-09-18): three more terms.
            if (language is not null) must.Add(m => m.Term(t => t.Field("language.keyword").Value(language)));
            if (audience is not null) must.Add(m => m.Term(t => t.Field("audience.keyword").Value(audience)));
            if (client is not null) must.Add(m => m.Term(t => t.Field("client.keyword").Value(client)));
            // "open" is every state but archived, so it is the one status that subtracts rather than selects.
            var openOnly = string.Equals(status, "open", StringComparison.OrdinalIgnoreCase);
            if (status is not null && !openOnly) must.Add(m => m.Term(t => t.Field("status.keyword").Value(status)));
            var response = await Client.SearchAsync<ProductionDto>(s => s
                .Indices(Index(tenantId))
                .Size(size)
                .Sort(so => so.Field("startedAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q =>
                {
                    if (openOnly) q.Bool(b => b.Must(must.ToArray()).MustNot(n => n.Term(t => t.Field("status.keyword").Value("archived"))));
                    else q.Bool(b => b.Must(must.ToArray()));
                }));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Productions read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetProductionsAsync), tenantId);
            return (false, []);
        }
    }

    /// <summary>One aggregation over the tenant's index: documents by type and status; assets by kind and status with the seconds and characters of the ready ones.</summary>
    public Task<(bool Success, ActivityDto Activity)> TryGetActivityAsync(string tenantId)
        => ActivityOverAsync(Index(tenantId), ignoreUnavailable: false, scope: tenantId);

    /// <summary>The same aggregation over every tenant's partition — the platform catalogue's read (see <see cref="TryGetAccountsAsync"/>).</summary>
    public Task<(bool Success, ActivityDto Activity)> TryGetPlatformActivityAsync()
        => ActivityOverAsync($"*-{settings.PlatformElasticSearchIndex}", ignoreUnavailable: true, scope: "platform");

    private async Task<(bool Success, ActivityDto Activity)> ActivityOverAsync(string indices, bool ignoreUnavailable, string scope)
    {
        var activity = new ActivityDto();
        var now = DateTime.UtcNow;
        var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        activity.VoiceMonthStart = monthStart;
        try
        {
            var response = await Client.SearchAsync<AssetDto>(s => s
                .Indices(indices)
                .IgnoreUnavailable(ignoreUnavailable)
                .Size(0)
                .Aggregations(a => a
                    .Add("by_type", agg => agg
                        .Terms(t => t.Field("docType.keyword").Size(20))
                        .Aggregations(sub => sub.Add("by_status", st => st.Terms(t => t.Field("status.keyword").Size(20)))))
                    .Add("assets", agg => agg
                        .Filter(f => f.Term(t => t.Field("docType.keyword").Value("Asset")))
                        .Aggregations(sub => sub.Add("by_kind", k => k
                            .Terms(t => t.Field("kind.keyword").Size(20))
                            .Aggregations(s2 => s2.Add("by_status", st => st
                                .Terms(t => t.Field("status.keyword").Size(10))
                                .Aggregations(s3 => s3
                                    .Add("seconds", x => x.Sum(m => m.Field("durationSeconds")))
                                    .Add("chars", x => x.Sum(m => m.Field("characters")))
                                    .Add("billed", x => x.Sum(m => m.Field("charactersBilled")))
                                    // Takes from before 2026-09-22 carry no charactersBilled at all: their characters were billed whole. A present 0 is a copy.
                                    .Add("legacy", x => x.Missing(mi => mi.Field("charactersBilled")).Aggregations(la => la.Add("chars", c => c.Sum(m => m.Field("characters")))))))))))
                    // This month's speech by who spoke it (2026-10-07, Synion.Docs#11): ready narrations that say their provider, since the 1st.
                    .Add("voice_month", agg => agg
                        .Filter(f => f.Bool(b => b.Must(
                            m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                            m => m.Term(t => t.Field("kind.keyword").Value("narration")),
                            m => m.Term(t => t.Field("status.keyword").Value("ready")),
                            m => m.Range(r => r.Date(dr => dr.Field("readyAt").Gte(monthStart))))))
                        .Aggregations(sub => sub.Add("by_provider", p => p
                            .Terms(t => t.Field("speechProvider.keyword").Size(10))
                            .Aggregations(s2 => s2
                                .Add("chars", x => x.Sum(m => m.Field("characters")))
                                .Add("billed", x => x.Sum(m => m.Field("charactersBilled")))))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, activity); // no index yet: nothing done yet
                logger.LogError("Activity read failed for {Scope}: HTTP {Status}", scope, response.ApiCallDetails?.HttpStatusCode);
                return (false, activity);
            }
            if (response.Aggregations is null) return (true, activity);
            if (response.Aggregations.TryGetValue("by_type", out var byType) && byType is StringTermsAggregate types)
                foreach (var b in types.Buckets)
                {
                    var statuses = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    if (b.Aggregations.TryGetValue("by_status", out var bs) && bs is StringTermsAggregate st)
                        foreach (var sb in st.Buckets) statuses[sb.Key.ToString() ?? string.Empty] = sb.DocCount;
                    activity.ByType[b.Key.ToString() ?? string.Empty] = statuses;
                    activity.Totals[b.Key.ToString() ?? string.Empty] = b.DocCount;
                }
            if (response.Aggregations.TryGetValue("assets", out var assets) && assets is FilterAggregate fa && fa.Aggregations.TryGetValue("by_kind", out var bk) && bk is StringTermsAggregate kinds)
                foreach (var kb in kinds.Buckets)
                {
                    var kind = kb.Key.ToString() ?? string.Empty;
                    var statuses = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    if (kb.Aggregations.TryGetValue("by_status", out var bs) && bs is StringTermsAggregate st)
                        foreach (var sb in st.Buckets)
                        {
                            var status = sb.Key.ToString() ?? string.Empty;
                            statuses[status] = sb.DocCount;
                            if (!string.Equals(status, "ready", StringComparison.OrdinalIgnoreCase)) continue;
                            var seconds = sb.Aggregations.TryGetValue("seconds", out var sa) && sa is SumAggregate sum ? (long)Math.Round(sum.Value ?? 0) : 0;
                            var chars = sb.Aggregations.TryGetValue("chars", out var ca) && ca is SumAggregate csum ? (long)Math.Round(csum.Value ?? 0) : 0;
                            if (string.Equals(kind, "capture", StringComparison.OrdinalIgnoreCase)) activity.FootageSeconds += seconds;
                            if (string.Equals(kind, "render", StringComparison.OrdinalIgnoreCase)) activity.VideoSeconds += seconds;
                            if (string.Equals(kind, "narration", StringComparison.OrdinalIgnoreCase))
                            {
                                activity.CharactersVoiced += chars;
                                // Billed = what carries charactersBilled (a copy is a present 0) + the characters of takes from before the field existed (billed whole).
                                var billed = sb.Aggregations.TryGetValue("billed", out var ba) && ba is SumAggregate bsum ? (long)Math.Round(bsum.Value ?? 0) : 0;
                                var legacy = sb.Aggregations.TryGetValue("legacy", out var la) && la is MissingAggregate missing && missing.Aggregations.TryGetValue("chars", out var lc) && lc is SumAggregate lsum ? (long)Math.Round(lsum.Value ?? 0) : 0;
                                activity.CharactersBilled += billed + legacy;
                            }
                        }
                    activity.Assets[kind] = statuses;
                }
            if (response.Aggregations.TryGetValue("voice_month", out var month) && month is FilterAggregate mf && mf.Aggregations.TryGetValue("by_provider", out var bp) && bp is StringTermsAggregate providers)
                foreach (var pb in providers.Buckets)
                {
                    var chars = pb.Aggregations.TryGetValue("chars", out var ca) && ca is SumAggregate csum ? (long)Math.Round(csum.Value ?? 0) : 0;
                    var billed = pb.Aggregations.TryGetValue("billed", out var ba) && ba is SumAggregate bsum ? (long)Math.Round(bsum.Value ?? 0) : 0;
                    activity.VoiceThisMonth.Add(new VoiceSpend { Provider = pb.Key.ToString() ?? string.Empty, CharactersBilled = billed, CharactersReused = Math.Max(0, chars - billed) });
                }
            return (true, activity);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for {Scope}", nameof(ActivityOverAsync), scope);
            return (false, activity);
        }
    }

    public async Task<(bool Success, ProductionDto? Production)> TryGetProductionAsync(string tenantId, string productionId)
    {
        try
        {
            var response = await Client.GetAsync<ProductionDto>(productionId, d => d.Index(Index(tenantId)));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Production read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = OfType(response.Found ? response.Source : null, "Production", p => p.DocType);
            if (doc is not null && !string.IsNullOrWhiteSpace(doc.TenantId) && !string.Equals(doc.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogError("Production {Id} in index of tenant {TenantId} names another tenant: refusing to serve it", productionId, tenantId);
                return (true, null);
            }
            return (true, doc);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetProductionAsync), tenantId);
            return (false, null);
        }
    }

    /// <summary>
    /// One page of a project's library, newest first, with the cursor for the next and the TOTAL behind it. Paged with
    /// search_after on (createdAt, id) rather than from/size: a library runs to thousands (one narration asset per
    /// scene per take, a frame per recorded step, every render), and deep from/size paging gets slower the further in
    /// it goes while search_after does not. The id is the tiebreaker, so two assets written in the same millisecond
    /// cannot be skipped or served twice across a page boundary.
    /// </summary>
    public async Task<AssetPage> TryGetAssetsAsync(string tenantId, string? projectId, string? productionId, string? kind, string? status, int size, string? cursor, string? key, string? tag, string? source = null)
    {
        try
        {
            var must = new List<Action<QueryDescriptor<AssetDto>>> { m => m.Term(t => t.Field("docType.keyword").Value("Asset")) };
            if (projectId is not null) must.Add(m => m.Term(t => t.Field("projectId.keyword").Value(projectId)));
            if (productionId is not null) must.Add(m => m.Term(t => t.Field("productionId.keyword").Value(productionId)));
            if (kind is not null) must.Add(m => m.Term(t => t.Field("kind.keyword").Value(kind)));
            if (status is not null) must.Add(m => m.Term(t => t.Field("status.keyword").Value(status)));
            // describe-asset (2026-09-18): the module key is one asset's; a tag is a keyword on a real array, not a JSON string.
            if (key is not null) must.Add(m => m.Term(t => t.Field("moduleKey.keyword").Value(key)));
            if (tag is not null) must.Add(m => m.Term(t => t.Field("tags.keyword").Value(tag)));
            // Who made it (Sudio.Docs#135, 2026-10-21): the person's own uploads among hundreds of drawn panels, filtered in the store.
            if (source is not null) must.Add(m => m.Term(t => t.Field("source.keyword").Value(source)));
            var after = AssetCursor.Read(cursor);

            var response = await Client.SearchAsync<AssetDto>(s =>
            {
                s.Indices(Index(tenantId))
                 .Size(size)
                 .TrackTotalHits(new global::Elastic.Clients.Elasticsearch.Core.Search.TrackHits(true))
                 // TWO sorts, built as a list: chaining .Field().Field() on the descriptor REPLACES the sort rather
                 // than adding to it, and search_after then fails with "2 value(s) but sort has 1".
                 .Sort(
                 [
                     new SortOptions { Field = new FieldSort { Field = "createdAt", Order = SortOrder.Desc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } },
                     new SortOptions { Field = new FieldSort { Field = "id.keyword", Order = SortOrder.Desc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Keyword } }
                 ])
                 .Query(q =>
                 {
                     if (projectId is null)
                         q.Bool(b => b.Must(must.ToArray()).MustNot(n => n.Exists(e => e.Field("projectId"))));
                     else
                         q.Bool(b => b.Must(must.ToArray()));
                 });
                if (after is not null) s.SearchAfter(FieldValue.Long(after.Value.CreatedAtMs), FieldValue.String(after.Value.Id));
            });
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return new AssetPage(true, [], null, 0);
                logger.LogError("Assets read failed for tenant {TenantId}: HTTP {Status} — {Reason}", tenantId,
                    response.ApiCallDetails?.HttpStatusCode, response.ElasticsearchServerError?.Error?.ToString() ?? response.DebugInformation);
                return new AssetPage(false, [], null, 0);
            }
            var assets = response.Documents.ToArray();
            var total = response.Total >= 0 ? response.Total : assets.Length;
            // A next cursor only when there IS a next page: a caller that reads to the end is told so, and never
            // asks for a page that is not there.
            var last = assets.Length == size && assets.Length > 0 ? assets[^1] : null;
            var next = last is null ? null : AssetCursor.Write(last.CreatedAt, last.Id);
            return new AssetPage(true, assets, next, total);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetAssetsAsync), tenantId);
            return new AssetPage(false, [], null, 0);
        }
    }

    public async Task<(bool Success, AssetDto[] Transcripts)> TryGetTranscriptsAsync(string tenantId, string? sourceAssetId, DateTime? createdAfter, int size)
    {
        try
        {
            var must = new List<Action<QueryDescriptor<AssetDto>>>
            {
                m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                m => m.Term(t => t.Field("kind.keyword").Value("transcript"))
            };
            if (sourceAssetId is not null) must.Add(m => m.Term(t => t.Field("sourceAssetId.keyword").Value(sourceAssetId)));
            if (createdAfter is { } since) must.Add(m => m.Range(r => r.Date(dr => dr.Field("createdAt").Gte(since))));
            var response = await Client.SearchAsync<AssetDto>(s => s
                .Indices(Index(tenantId))
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Must(must.ToArray()))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Transcripts read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetTranscriptsAsync), tenantId);
            return (false, []);
        }
    }

    public async Task<(bool Success, WorkInFlight[] Work)> TryGetWorkInFlightAsync(DateTime pendingSince, DateTime readySince)
    {
        try
        {
            var response = await Client.SearchAsync<AssetDto>(s => s
                .Indices($"*-{settings.PlatformElasticSearchIndex}")
                .IgnoreUnavailable(true)
                .Size(0)
                // The studio's own work: a file a person uploads or imports waits on THEM (their PUT), never on the studio.
                .Query(q => q.Bool(b => b
                    .Must(m => m.Term(t => t.Field("docType.keyword").Value("Asset")))
                    .MustNot(
                        n => n.Term(t => t.Field("source.keyword").Value("upload")),
                        n => n.Term(t => t.Field("source.keyword").Value("import")))))
                .Aggregations(a => a
                    .Add("pending", agg => agg
                        .Filter(f => f.Bool(b => b.Must(
                            m => m.Term(t => t.Field("status.keyword").Value("pending")),
                            m => m.Range(r => r.Date(dr => dr.Field("createdAt").Gte(pendingSince))))))
                        .Aggregations(sub => sub.Add("by_kind", k => k
                            .Terms(t => t.Field("kind.keyword").Size(30))
                            .Aggregations(s2 => s2.Add("oldest", x => x.Min(m => m.Field("createdAt")))))))
                    .Add("ready", agg => agg
                        .Filter(f => f.Bool(b => b.Must(
                            m => m.Term(t => t.Field("status.keyword").Value("ready")),
                            m => m.Range(r => r.Date(dr => dr.Field("readyAt").Gte(readySince))))))
                        .Aggregations(sub => sub.Add("by_kind", k => k.Terms(t => t.Field("kind.keyword").Size(30)))))));
            if (!response.IsValidResponse)
            {
                logger.LogError("Work-in-flight read failed: HTTP {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            var work = new Dictionary<string, WorkInFlight>(StringComparer.OrdinalIgnoreCase);
            if (response.Aggregations?.TryGetValue("pending", out var p) == true && p is FilterAggregate pf && pf.Aggregations.TryGetValue("by_kind", out var pk) && pk is StringTermsAggregate pkinds)
                foreach (var b in pkinds.Buckets)
                {
                    var kind = b.Key.ToString() ?? string.Empty;
                    DateTime? oldest = b.Aggregations.TryGetValue("oldest", out var o) && o is MinAggregate min && min.Value is { } ms
                        ? DateTime.UnixEpoch.AddMilliseconds(ms) : null;
                    work[kind] = new WorkInFlight(kind, b.DocCount, oldest, 0);
                }
            if (response.Aggregations?.TryGetValue("ready", out var r) == true && r is FilterAggregate rf && rf.Aggregations.TryGetValue("by_kind", out var rk) && rk is StringTermsAggregate rkinds)
                foreach (var b in rkinds.Buckets)
                {
                    var kind = b.Key.ToString() ?? string.Empty;
                    work[kind] = work.TryGetValue(kind, out var w) ? w with { ReadyLastHour = b.DocCount } : new WorkInFlight(kind, 0, null, b.DocCount);
                }
            return (true, work.Values.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetWorkInFlightAsync));
            return (false, []);
        }
    }

    public async Task<(bool Success, DateTime[] Times)> TryGetOldestStartedAsync(string tenantId, string kind, DateTime createdAfter, int take)
    {
        try
        {
            var must = new List<Action<QueryDescriptor<AssetDto>>>
            {
                m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                m => m.Term(t => t.Field("kind.keyword").Value(kind)),
                m => m.Range(r => r.Date(dr => dr.Field("createdAt").Gte(createdAfter)))
            };
            // As TryCountStoryboardsAsync counts: a version that drew nothing is not one of the day's boards.
            var mustNot = new List<Action<QueryDescriptor<AssetDto>>>();
            if (kind == "storyboard") mustNot.Add(n => n.Term(t => t.Field("drawsNothing").Value(true)));
            var response = await Client.SearchAsync<AssetDto>(s => s
                .Indices(Index(tenantId))
                .Size(take)
                .Source(new global::Elastic.Clients.Elasticsearch.Core.Search.SourceConfig(new global::Elastic.Clients.Elasticsearch.Core.Search.SourceFilter { Includes = new[] { "createdAt" } }))
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Asc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Must(must.ToArray()).MustNot(mustNot.ToArray()))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Oldest-started read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.Select(d => d.CreatedAt).ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetOldestStartedAsync), tenantId);
            return (false, []);
        }
    }

    public async Task<(bool Success, long Renders, long Seconds)> TryGetFinishedVideoAsync(string tenantId, DateTime readyAfter)
    {
        try
        {
            var response = await Client.SearchAsync<AssetDto>(s => s
                .Indices(Index(tenantId))
                .Size(0)
                .TrackTotalHits(new global::Elastic.Clients.Elasticsearch.Core.Search.TrackHits(true))
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                    m => m.Term(t => t.Field("kind.keyword").Value("render")),
                    m => m.Term(t => t.Field("status.keyword").Value("ready")),
                    m => m.Term(t => t.Field("source.keyword").Value("renderer")),
                    m => m.Range(r => r.Date(dr => dr.Field("readyAt").Gte(readyAfter))))))
                .Aggregations(a => a.Add("seconds", x => x.Sum(m => m.Field("durationSeconds")))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, 0, 0);
                logger.LogError("Finished-video read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, 0, 0);
            }
            long seconds = 0;
            if (response.Aggregations?.TryGetValue("seconds", out var sa) == true && sa is SumAggregate sum) seconds = (long)Math.Round(sum.Value ?? 0);
            return (true, response.Total, seconds);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetFinishedVideoAsync), tenantId);
            return (false, 0, 0);
        }
    }

    public async Task<(bool Success, AssetDto[] Assets)> TryGetNarrationsByHashAsync(string tenantId, IReadOnlyCollection<string> audioHashes)
    {
        if (audioHashes.Count == 0) return (true, []);
        try
        {
            // ONE document per identity — the newest usable one — by field collapse, so a hash with many takes can never crowd another
            // hash's only copy out of a fixed-size page. Usable is said in the query too (bytes, a key), not only by the planner.
            var response = await Client.SearchAsync<AssetDto>(s => s
                .Indices(Index(tenantId))
                .Size(Math.Min(audioHashes.Count, 1000))
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Collapse(c => c.Field("audioHash.keyword"))
                .Query(q => q.Bool(b => b
                    .Must(
                        m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                        m => m.Term(t => t.Field("kind.keyword").Value("narration")),
                        m => m.Term(t => t.Field("status.keyword").Value("ready")),
                        // ACROSS THE TENANT'S PROJECTS since 2026-09-22: a hit is COPIED under the new project's own key, so each
                        // project's retention still sweeps only its own bytes. The index is the tenant's; nothing crosses one.
                        m => m.Exists(e => e.Field("storageKey")),
                        m => m.Range(r => r.Number(n => n.Field("bytes").Gt(0))),
                        m => m.Terms(t => t.Field("audioHash.keyword").Terms(new TermsQueryField(audioHashes.Select(h => FieldValue.String(h)).ToArray()))))
                    .MustNot(n => n.Exists(e => e.Field("purgedAt"))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                // A tenant index maps fields as documents bring them. Until the FIRST take after 2026-09-22 lands, no document carries
                // audioHash, and Elasticsearch refuses to collapse on a field it has no mapping for (400, illegal_argument_exception:
                // "no mapping found for `audioHash.keyword` in order to collapse on"). No mapping = no document with the field = no
                // speech to copy: an empty answer, not a failure — found live on the first plan-narration after the deploy.
                // The structured reason and every root cause's, then the debug text: the server's words, not a type's ToString().
                var error = response.ElasticsearchServerError?.Error;
                var reason = string.Join(" | ", new[] { error?.Reason }.Concat(error?.RootCause?.Select(c => c.Reason) ?? []).Append(response.DebugInformation).Where(r => !string.IsNullOrWhiteSpace(r)));
                if (response.ApiCallDetails?.HttpStatusCode == 400 && reason.Contains("no mapping found", StringComparison.OrdinalIgnoreCase) && reason.Contains("collapse", StringComparison.OrdinalIgnoreCase))
                    return (true, []);
                logger.LogError("Narrations-by-hash read failed for tenant {TenantId}: HTTP {Status} — {Reason}", tenantId, response.ApiCallDetails?.HttpStatusCode, reason);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetNarrationsByHashAsync), tenantId);
            return (false, []);
        }
    }

    public async Task<(bool Success, AssetDto[] Assets)> TryGetDerivedAsync(string tenantId, string sourceAssetId, int size)
    {
        try
        {
            var response = await Client.SearchAsync<AssetDto>(s => s
                .Indices(Index(tenantId))
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                    m => m.Term(t => t.Field("sourceAssetId.keyword").Value(sourceAssetId))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Derived assets read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetDerivedAsync), tenantId);
            return (false, []);
        }
    }

    public async Task<(bool Success, Contracts.Model.Writing.ScriptDto? Script)> TryGetScriptAsync(string tenantId, string scriptId)
    {
        try
        {
            var response = await Client.GetAsync<Contracts.Model.Writing.ScriptDto>(scriptId, d => d.Index(Index(tenantId)));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Script read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = OfType(response.Found ? response.Source : null, "Script", p => p.DocType);
            if (doc is not null && !string.IsNullOrWhiteSpace(doc.TenantId) && !string.Equals(doc.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogError("Script in index of tenant {TenantId} names another tenant — refusing to serve it", tenantId);
                return (true, null);
            }
            return (true, doc);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetScriptAsync), tenantId);
            return (false, null);
        }
    }

    public async Task<(bool Success, Contracts.Model.Writing.ScriptDto[] Scripts)> TryGetScriptsAsync(string tenantId, string? projectId, int size)
    {
        try
        {
            var must = new List<Action<QueryDescriptor<Contracts.Model.Writing.ScriptDto>>> { m => m.Term(t => t.Field("docType.keyword").Value("Script")) };
            if (projectId is not null) must.Add(m => m.Term(t => t.Field("projectId.keyword").Value(projectId)));
            var response = await Client.SearchAsync<Contracts.Model.Writing.ScriptDto>(s => s
                .Indices(Index(tenantId))
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Must(must.ToArray()))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Scripts read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetScriptsAsync), tenantId);
            return (false, []);
        }
    }

    public async Task<(bool Success, LookDto? Look)> TryGetLookAsync(string tenantId, string lookId)
    {
        try
        {
            var response = await Client.GetAsync<LookDto>(lookId, d => d.Index(Index(tenantId)));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Look read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = OfType(response.Found ? response.Source : null, "Look", p => p.DocType);
            if (doc is not null && !string.IsNullOrWhiteSpace(doc.TenantId) && !string.Equals(doc.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogError("Look in index of tenant {TenantId} names another tenant — refusing to serve it", tenantId);
                return (true, null);
            }
            return (true, doc);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetLookAsync), tenantId);
            return (false, null);
        }
    }

    public async Task<(bool Success, LookDto[] Looks)> TryGetLooksAsync(string tenantId, string? projectId, int size)
    {
        try
        {
            var must = new List<Action<QueryDescriptor<LookDto>>> { m => m.Term(t => t.Field("docType.keyword").Value("Look")) };
            if (projectId is not null) must.Add(m => m.Term(t => t.Field("projectId.keyword").Value(projectId)));
            var response = await Client.SearchAsync<LookDto>(s => s
                .Indices(Index(tenantId))
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Must(must.ToArray()))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Looks read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetLooksAsync), tenantId);
            return (false, []);
        }
    }

    public async Task<(bool Success, Contracts.Model.Capturing.SessionDto? Session)> TryGetSessionAsync(string tenantId, string sessionId)
    {
        try
        {
            var response = await Client.GetAsync<Contracts.Model.Capturing.SessionDto>(sessionId, d => d.Index(Index(tenantId)));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Session read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = OfType(response.Found ? response.Source : null, "Session", p => p.DocType);
            if (doc is not null && !string.IsNullOrWhiteSpace(doc.TenantId) && !string.Equals(doc.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogError("Session in index of tenant {TenantId} names another tenant — refusing to serve it", tenantId);
                return (true, null);
            }
            return (true, doc);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetSessionAsync), tenantId);
            return (false, null);
        }
    }

    public async Task<(bool Success, Contracts.Model.Capturing.SessionDto[] Sessions)> TryGetSessionsAsync(string tenantId, int size)
    {
        try
        {
            var response = await Client.SearchAsync<Contracts.Model.Capturing.SessionDto>(s => s
                .Indices(Index(tenantId))
                .Size(size)
                .Sort(so => so.Field("requestedAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Term(t => t.Field("docType.keyword").Value("Session"))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Sessions read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetSessionsAsync), tenantId);
            return (false, []);
        }
    }

    public async Task<(bool Success, Contracts.Model.Publishing.PublicationDto[] Publications)> TryGetPublicationsAsync(string tenantId, string? projectId, string? productionId, int size)
    {
        try
        {
            var must = new List<Action<QueryDescriptor<Contracts.Model.Publishing.PublicationDto>>> { m => m.Term(t => t.Field("docType.keyword").Value("Publication")) };
            if (projectId is not null) must.Add(m => m.Term(t => t.Field("projectId.keyword").Value(projectId)));
            if (productionId is not null) must.Add(m => m.Term(t => t.Field("productionId.keyword").Value(productionId)));
            var response = await Client.SearchAsync<Contracts.Model.Publishing.PublicationDto>(s => s
                .Indices(Index(tenantId))
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Must(must.ToArray()))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Publications read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetPublicationsAsync), tenantId);
            return (false, []);
        }
    }

    public async Task<(bool Success, Contracts.Model.Publishing.PublicationDto? Publication)> TryGetPublicationAsync(string tenantId, string publicationId)
    {
        try
        {
            var response = await Client.GetAsync<Contracts.Model.Publishing.PublicationDto>(publicationId, d => d.Index(Index(tenantId)));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Publication read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = OfType(response.Found ? response.Source : null, "Publication", p => p.DocType);
            if (doc is not null && !string.IsNullOrWhiteSpace(doc.TenantId) && !string.Equals(doc.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)) return (true, null);
            return (true, doc);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetPublicationAsync), tenantId);
            return (false, null);
        }
    }

    public async Task<(bool Success, AssetDto? Asset)> TryGetAssetAsync(string tenantId, string assetId)
    {
        try
        {
            var response = await Client.GetAsync<AssetDto>(assetId, d => d.Index(Index(tenantId)));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Asset read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = OfType(response.Found ? response.Source : null, "Asset", p => p.DocType);
            if (doc is not null && !string.IsNullOrWhiteSpace(doc.TenantId) && !string.Equals(doc.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogError("Asset in index of tenant {TenantId} names another tenant — refusing to serve it", tenantId);
                return (true, null);
            }
            return (true, doc);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetAssetAsync), tenantId);
            return (false, null);
        }
    }

    public async Task<(bool Success, AssetDto[] Assets)> TryGetExpiredAssetsAsync(DateTime asOf, int size)
    {
        // Every tenant's partition at once: the pattern is Synion's alone on the shared cluster (the sibling platform's
        // indexes carry other suffixes), IgnoreUnavailable covers a cluster with no partition yet.
        var pattern = $"*-{settings.PlatformElasticSearchIndex}";
        try
        {
            // Only what the janitor can act on, said IN the query: a row with no storage key is skipped by it, and one left in the
            // capped, oldest-first page would hold its place there every night (2026-10-04: a storyboard has no key of its own; its
            // panels' pictures are image assets of their own, dated with it, and are listed here).
            var response = await Client.SearchAsync<AssetDto>(s => s
                .Indices(pattern)
                .IgnoreUnavailable(true)
                .Size(size)
                .Sort(so => so.Field("expiresAt", f => f.Order(SortOrder.Asc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b
                    .Must(
                        m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                        m => m.Range(r => r.Date(dr => dr.Field("expiresAt").Lte(asOf))),
                        m => m.Exists(e => e.Field("storageKey")))
                    .MustNot(n => n.Exists(e => e.Field("purgedAt"))))));
            if (!response.IsValidResponse)
            {
                logger.LogError("Expired assets read failed in {Pattern}: HTTP {Status}", pattern, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetExpiredAssetsAsync));
            return (false, []);
        }
    }

    /// <summary>
    /// The janitor's second work list: assets nothing points at any more. Two reads, not a join per asset — first every
    /// production and project across the platform (what is IN USE is small: the composition of each video plus each
    /// project's logo), then the candidates, filtered against that set in memory.
    ///
    /// A candidate is ready, unpurged, carries NO expiry of its own (the three rules that already work own those) and
    /// was created before the cut-off. WHY one is unused is decided by Assets.ReasonUnused — the same function the edge
    /// calls to put a countdown on the page, so what a person is shown and what the janitor takes cannot disagree.
    /// </summary>
    public async Task<(bool Success, UnusedAsset[] Assets)> TryGetUnusedAssetsAsync(DateTime olderThan, int size)
    {
        var pattern = $"*-{settings.PlatformElasticSearchIndex}";
        try
        {
            var inUse = await Client.SearchAsync<ProductionDto>(s => s
                .Indices(pattern).IgnoreUnavailable(true).Size(2000)
                .Query(q => q.Term(t => t.Field("docType.keyword").Value("Production"))));
            if (!inUse.IsValidResponse) { LogUnusedFailure(pattern, inUse.ApiCallDetails?.HttpStatusCode, "productions"); return (false, []); }
            var projects = await Client.SearchAsync<ProjectDto>(s => s
                .Indices(pattern).IgnoreUnavailable(true).Size(2000)
                .Query(q => q.Term(t => t.Field("docType.keyword").Value("Project"))));
            if (!projects.IsValidResponse) { LogUnusedFailure(pattern, projects.ApiCallDetails?.HttpStatusCode, "projects"); return (false, []); }

            // The scripts the live productions chose: what a scene is cut from is held like the footage slot. A failed
            // read stops the sweep - "could not read" must never become "nothing points at it".
            var chosen = inUse.Documents.Select(p => p.ScriptId).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var scripts = new List<Contracts.Model.Writing.ScriptDto>();
            foreach (var batch in chosen.Chunk(500))
            {
                var found = await Client.SearchAsync<Contracts.Model.Writing.ScriptDto>(s => s
                    .Indices(pattern).IgnoreUnavailable(true).Size(batch.Length)
                    .Query(q => q.Bool(b => b.Must(
                        m => m.Term(t => t.Field("docType.keyword").Value("Script")),
                        m => m.Ids(i => i.Values(new global::Elastic.Clients.Elasticsearch.Ids(batch.Select(id => new global::Elastic.Clients.Elasticsearch.Id(id))))))))) ;
                if (!found.IsValidResponse) { LogUnusedFailure(pattern, found.ApiCallDetails?.HttpStatusCode, "scripts"); return (false, []); }
                scripts.AddRange(found.Documents);
            }

            // What holds an asset, built once — the same object the EDGE builds to show a person the same answer.
            var held = Holdings.Of(inUse.Documents, projects.Documents.Select(pr => pr.LogoAssetId), scripts);

            var candidates = await Client.SearchAsync<AssetDto>(s => s
                .Indices(pattern).IgnoreUnavailable(true)
                .Size(Math.Min(size * 4, 4000))
                .Sort([new SortOptions { Field = new FieldSort { Field = "createdAt", Order = SortOrder.Asc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } }])
                .Query(q => q.Bool(b => b
                    .Must(
                        m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                        m => m.Term(t => t.Field("status.keyword").Value("ready")),
                        m => m.Range(r => r.Date(dr => dr.Field("createdAt").Lt(olderThan))))
                    .MustNot(
                        n => n.Exists(e => e.Field("purgedAt")),
                        n => n.Exists(e => e.Field("expiresAt")),
                        n => n.Term(t => t.Field("kind.keyword").Value("render"))))));
            if (!candidates.IsValidResponse) { LogUnusedFailure(pattern, candidates.ApiCallDetails?.HttpStatusCode, "candidates"); return (false, []); }

            var unused = new List<UnusedAsset>();
            foreach (var a in candidates.Documents)
            {
                if (string.IsNullOrWhiteSpace(a.StorageKey) || string.IsNullOrWhiteSpace(a.ProjectId)) continue;
                var reason = Assets.ReasonUnused(a, held);
                if (reason is not null) unused.Add(new UnusedAsset(a, reason));
                if (unused.Count >= size) break;
            }
            return (true, unused.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetUnusedAssetsAsync));
            return (false, []);
        }
    }

    /// <summary>
    /// Finished renders with no transcript naming them (2026-09-17). Three searches and two anti-joins, the same shape as
    /// the unused sweep above: every READY render that carries no expiry (an expiry means superseded or archived — its
    /// words would be purged with it), minus every render some live transcript already names as its source, minus every
    /// render of an account that is gone.
    ///
    /// What is listed here is BILLED by the minute, so the list carries the frugality: a render Synion already wrote the
    /// words of (a cut made from a script, whose .srt sits beside it as captionsUrl) is never on it, and a closed
    /// account's render is never on it. The janitor asks for what this returns and asks again on the next run, so a row
    /// it can never act on is not one wasted call — it is one every run, for as long as the row is in the store.
    /// </summary>
    public async Task<(bool Success, AssetDto[] Renders)> TryGetRendersWithoutWordsAsync(DateTime olderThan, int size)
    {
        var pattern = $"*-{settings.PlatformElasticSearchIndex}";
        try
        {
            var transcripts = await Client.SearchAsync<AssetDto>(s => s
                .Indices(pattern).IgnoreUnavailable(true).Size(4000)
                .Query(q => q.Bool(b => b
                    .Must(
                        m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                        m => m.Term(t => t.Field("kind.keyword").Value("transcript")))
                    .MustNot(n => n.Exists(e => e.Field("purgedAt"))))));
            if (!transcripts.IsValidResponse) { LogUnusedFailure(pattern, transcripts.ApiCallDetails?.HttpStatusCode, "transcripts"); return (false, []); }
            var withWords = transcripts.Documents
                .Where(t => !string.IsNullOrWhiteSpace(t.SourceAssetId))
                .Select(t => t.SourceAssetId!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Accounts that are GONE. Closing one dates every file it holds for removal at once, so its renders leave
            // this list by their expiry — but a render that lands after the close carries no expiry and would be asked
            // for, and paid for, with nobody left to read it. The ACCOUNT is asked, not the row, so there is one rule.
            var closedAccounts = await Client.SearchAsync<UserProfile>(s => s
                .Indices(pattern).IgnoreUnavailable(true).Size(4000)
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value("UserProfile")),
                    m => m.Exists(e => e.Field("closedAt"))))));
            if (!closedAccounts.IsValidResponse) { LogUnusedFailure(pattern, closedAccounts.ApiCallDetails?.HttpStatusCode, "closed accounts"); return (false, []); }
            var gone = closedAccounts.Documents.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var renders = await Client.SearchAsync<AssetDto>(s => s
                .Indices(pattern).IgnoreUnavailable(true)
                .Size(Math.Min(size * 4, 4000))
                .Sort([new SortOptions { Field = new FieldSort { Field = "createdAt", Order = SortOrder.Asc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } }])
                .Query(q => q.Bool(b => b
                    .Must(
                        m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                        m => m.Term(t => t.Field("kind.keyword").Value("render")),
                        m => m.Term(t => t.Field("status.keyword").Value("ready")),
                        m => m.Range(r => r.Date(dr => dr.Field("createdAt").Lt(olderThan))))
                    .MustNot(
                        n => n.Exists(e => e.Field("purgedAt")),
                        n => n.Exists(e => e.Field("expiresAt")),
                        // Measured silent when the bytes landed (2026-09-18) AND nothing written beside it: nothing to
                        // hear, and the edge would refuse the ask every run. A captioned render IS listed (since
                        // 2026-09-18): its words are read off the .srt — free and exact — so every
                        // finished video gets its transcript, heard or read. Null hasAudio (not measured) stays listed.
                        n => n.Bool(sb => sb.Must(
                            sm => sm.Term(t => t.Field("hasAudio").Value(false)),
                            sm => sm.Bool(nb => nb.MustNot(nn => nn.Range(r => r.Number(nr => nr.Field("captionsBytes").Gt(0)))))))))));
            if (!renders.IsValidResponse) { LogUnusedFailure(pattern, renders.ApiCallDetails?.HttpStatusCode, "renders"); return (false, []); }

            var without = renders.Documents
                .Where(r => !string.IsNullOrWhiteSpace(r.ProjectId) && !withWords.Contains(r.Id) && !gone.Contains(r.TenantId))
                .Take(size)
                .ToArray();
            return (true, without);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetRendersWithoutWordsAsync));
            return (false, []);
        }
    }

    private void LogUnusedFailure(string pattern, int? status, string what) =>
        logger.LogError("Unused assets read failed in {Pattern} ({What}): HTTP {Status}", pattern, what, status);

    public async Task<(bool Success, SupportMessageDto[] Messages)> TryGetSupportThreadAsync(string tenantId, int size)
    {
        try
        {
            var response = await Client.SearchAsync<SupportMessageDto>(s => s
                .Indices(Index(tenantId))
                .IgnoreUnavailable(true)
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Asc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Should(
                    sh => sh.Term(t => t.Field("docType.keyword").Value(SupportDocTypes.Feedback)),
                    sh => sh.Term(t => t.Field("docType.keyword").Value(SupportDocTypes.SupportReply))).MinimumShouldMatch(1))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);   // no index yet: nothing said yet
                logger.LogError("Support thread read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetSupportThreadAsync), tenantId);
            return (false, []);
        }
    }

    public async Task<(bool Success, SupportMessageDto[] Feedbacks)> TryGetFeedbacksAsync(int size)
    {
        var pattern = $"*-{settings.PlatformElasticSearchIndex}";
        try
        {
            var response = await Client.SearchAsync<SupportMessageDto>(s => s
                .Indices(pattern)
                .IgnoreUnavailable(true)
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Term(t => t.Field("docType.keyword").Value(SupportDocTypes.Feedback))));
            if (!response.IsValidResponse)
            {
                logger.LogError("Feedback read failed in {Pattern}: HTTP {Status}", pattern, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetFeedbacksAsync));
            return (false, []);
        }
    }

    public async Task<(bool Success, SupportMessageDto[] Messages)> TryGetSupportMessagesAsync(int size)
    {
        var pattern = $"*-{settings.PlatformElasticSearchIndex}";
        try
        {
            // Newest first, then the cap: what a cap drops is the oldest, never the answer that closed a thread yesterday.
            var response = await Client.SearchAsync<SupportMessageDto>(s => s
                .Indices(pattern)
                .IgnoreUnavailable(true)
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Should(
                    sh => sh.Term(t => t.Field("docType.keyword").Value(SupportDocTypes.Feedback)),
                    sh => sh.Term(t => t.Field("docType.keyword").Value(SupportDocTypes.SupportReply))).MinimumShouldMatch(1))));
            if (!response.IsValidResponse)
            {
                logger.LogError("Support messages read failed in {Pattern}: HTTP {Status}", pattern, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetSupportMessagesAsync));
            return (false, []);
        }
    }

    public async Task<(bool Success, UserProfile[] Accounts)> TryGetAccountsAsync(int size)
    {
        // Every tenant's partition at once, like the janitor's list: the pattern is Synion's alone on the shared cluster.
        var pattern = $"*-{settings.PlatformElasticSearchIndex}";
        try
        {
            var response = await Client.SearchAsync<UserProfile>(s => s
                .Indices(pattern)
                .IgnoreUnavailable(true)
                .Size(size)
                .Sort(so => so.Field("billingStart", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Term(t => t.Field("docType.keyword").Value("UserProfile"))));
            if (!response.IsValidResponse)
            {
                logger.LogError("Accounts read failed in {Pattern}: HTTP {Status}", pattern, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetAccountsAsync));
            return (false, []);
        }
    }

    public async Task<(bool Success, RegistrationDto? Registration)> TryGetRegistrationAsync(string registrationId)
    {
        try
        {
            var response = await Client.GetAsync<RegistrationDto>(registrationId, d => d.Index(RegistrationsIndex));
            if (response.ApiCallDetails?.HttpStatusCode == 404)
                return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Registration read failed: HTTP {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            return (true, OfType(response.Found ? response.Source : null, "Registration", r => r.DocType));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetRegistrationAsync));
            return (false, null);
        }
    }

    public async Task<(bool Success, RegistrationDto? Registration)> TryGetPendingRegistrationByUserCodeAsync(string userCode)
    {
        try
        {
            var response = await Client.SearchAsync<RegistrationDto>(s => s
                .Indices(RegistrationsIndex)
                .Size(1)
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value("Registration")),
                    m => m.Term(t => t.Field("status.keyword").Value(RegistrationStatus.Pending)),
                    m => m.Term(t => t.Field("userCode.keyword").Value(userCode)),
                    m => m.Range(r => r.Date(dr => dr.Field("expiresAt").Gt(DateTime.UtcNow)))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404)
                    return (true, null);
                logger.LogError("Registration lookup by code failed: HTTP {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            return (true, response.Documents.FirstOrDefault());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetPendingRegistrationByUserCodeAsync));
            return (false, null);
        }
    }

    public async Task<(bool Success, RegistrationDto[] Registrations)> TryGetRegistrationsOfAccountAsync(string tenantId, int size)
    {
        try
        {
            var response = await Client.SearchAsync<RegistrationDto>(s => s
                .Indices(RegistrationsIndex)
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value("Registration")),
                    m => m.Term(t => t.Field("tenantId.keyword").Value(tenantId))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Registrations of an account read failed: HTTP {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetRegistrationsOfAccountAsync));
            return (false, []);
        }
    }

    // ── an administrator's agent (Synion.Docs#93, slice 3): the platform partition, like a registration ──
    public async Task<(bool Success, AdminRegistrationDto? Registration)> TryGetAdminRegistrationAsync(string registrationId)
    {
        try
        {
            var response = await Client.GetAsync<AdminRegistrationDto>(registrationId, d => d.Index(RegistrationsIndex));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Admin registration read failed: HTTP {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            return (true, OfType(response.Found ? response.Source : null, "AdminRegistration", r => r.DocType));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetAdminRegistrationAsync));
            return (false, null);
        }
    }

    public async Task<(bool Success, AdminRegistrationDto[] Registrations)> TryGetPendingAdminRegistrationsAsync(int size)
    {
        try
        {
            var response = await Client.SearchAsync<AdminRegistrationDto>(s => s
                .Indices(RegistrationsIndex)
                .IgnoreUnavailable(true)
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Asc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value("AdminRegistration")),
                    m => m.Term(t => t.Field("status.keyword").Value(RegistrationStatus.Pending)),
                    m => m.Range(r => r.Date(dr => dr.Field("expiresAt").Gt(DateTime.UtcNow)))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Pending admin registrations read failed: HTTP {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetPendingAdminRegistrationsAsync));
            return (false, []);
        }
    }

    public async Task<(bool Success, AdministratorDto? Administrator)> TryGetAdministratorAsync(string adminId)
    {
        try
        {
            var response = await Client.GetAsync<AdministratorDto>(adminId, d => d.Index(RegistrationsIndex));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Administrator read failed: HTTP {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            return (true, OfType(response.Found ? response.Source : null, "Administrator", r => r.DocType));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetAdministratorAsync));
            return (false, null);
        }
    }

    public async Task<(bool Success, AdministratorDto[] Administrators)> TryGetAdministratorsAsync(int size)
    {
        try
        {
            var response = await Client.SearchAsync<AdministratorDto>(s => s
                .Indices(RegistrationsIndex)
                .IgnoreUnavailable(true)
                .Size(size)
                .Sort(so => so.Field("apiKeyGeneratedAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Term(t => t.Field("docType.keyword").Value("Administrator"))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Administrators read failed: HTTP {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetAdministratorsAsync));
            return (false, []);
        }
    }

    public async Task<(bool Success, AdministratorDto? Administrator)> TryFindAdministratorByKeyHashAsync(string apiKeyHash)
    {
        try
        {
            // One lowercase hex token, matched as keyword or as text, like an account's key hash; two holders of one hash is nobody.
            var response = await Client.SearchAsync<AdministratorDto>(s => s
                .Indices(RegistrationsIndex)
                .IgnoreUnavailable(true)
                .Size(2)
                .Query(q => q.Bool(b => b
                    .Must(m => m.Term(t => t.Field("docType.keyword").Value("Administrator")))
                    .Should(
                        sh => sh.Term(t => t.Field("hash.keyword").Value(apiKeyHash)),
                        sh => sh.Term(t => t.Field("hash").Value(apiKeyHash)))
                    .MinimumShouldMatch(1))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
                logger.LogError("Administrator lookup by key failed: HTTP {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var found = response.Documents.Where(a => a.OpensWith(apiKeyHash)).ToArray();
            return (true, found.Length == 1 ? found[0] : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryFindAdministratorByKeyHashAsync));
            return (false, null);
        }
    }

    // ── shared workspaces (Synion.Accounting's Collaborating projection, 2026-10-14, Synion.Docs#94) ──
    // The Member document is read by id on every request a member makes on a workspace's route (the gates); the lists are searches.

    public async Task<(bool Success, MemberDto? Member)> TryGetMemberAsync(string workspaceId, string personId)
    {
        if (string.IsNullOrWhiteSpace(workspaceId) || string.IsNullOrWhiteSpace(personId)) return (true, null);
        var workspace = workspaceId.Trim().ToLowerInvariant();
        try
        {
            var response = await Client.GetAsync<MemberDto>($"member:{personId.Trim().ToLowerInvariant()}", d => d.Index(Index(workspace)));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Member read failed for workspace {Workspace}: HTTP {Status}", workspace, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = OfType(response.Found ? response.Source : null, "Member", m => m.DocType);
            // The document names its own workspace: one found under another partition's name is never a membership of this one.
            return (true, doc is not null && string.Equals(doc.WorkspaceId, workspace, StringComparison.Ordinal) ? doc : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for workspace {Workspace}", nameof(TryGetMemberAsync), workspace);
            return (false, null);
        }
    }

    public async Task<(bool Success, MemberDto[] Members)> TryGetMembersAsync(string workspaceId)
    {
        var workspace = workspaceId.Trim().ToLowerInvariant();
        var (ok, members) = await SearchDocsAsync<MemberDto>(Index(workspace), "Member", null, null, ascending: true, size: 200);
        return (ok, members.Where(m => string.Equals(m.WorkspaceId, workspace, StringComparison.Ordinal))
            .OrderBy(m => m.Role == WorkspaceRoles.Owner ? 0 : 1).ThenBy(m => m.CreatedAt).ToArray());
    }

    public Task<(bool Success, MembershipDto[] Memberships)> TryGetMembershipsAsync(string personId) =>
        SearchDocsAsync<MembershipDto>(Index(personId), "Membership", null, null, ascending: true, size: 200);

    public async Task<(bool Success, InvitationDto? Invitation)> TryGetInvitationAsync(string invitationId)
    {
        if (string.IsNullOrWhiteSpace(invitationId)) return (true, null);
        try
        {
            var response = await Client.GetAsync<InvitationDto>(invitationId.Trim().ToLowerInvariant(), d => d.Index(RegistrationsIndex));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Invitation read failed: HTTP {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            return (true, OfType(response.Found ? response.Source : null, "Invitation", i => i.DocType));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetInvitationAsync));
            return (false, null);
        }
    }

    public Task<(bool Success, InvitationDto[] Invitations)> TryGetInvitationsForEmailAsync(string email) =>
        SearchDocsAsync<InvitationDto>(RegistrationsIndex, "Invitation", "email.keyword", email.Trim().ToLowerInvariant(), ascending: false, size: 200);

    public Task<(bool Success, InvitationDto[] Invitations)> TryGetPendingInvitationsOfWorkspaceAsync(string workspaceId) =>
        SearchDocsAsync<InvitationDto>(RegistrationsIndex, "Invitation", "workspaceId.keyword", workspaceId.Trim().ToLowerInvariant(), ascending: false, size: 200,
            also: ("status.keyword", "pending"));

    public Task<(bool Success, ChangeDto[] Changes)> TryGetChangesAsync(string tenantId, string? projectId, string? productionId, int size) =>
        productionId is not null
            ? SearchDocsAsync<ChangeDto>(Index(tenantId), "Change", "productionId.keyword", productionId, ascending: false, size: size,
                also: projectId is null ? null : ("projectId.keyword", projectId))
            : SearchDocsAsync<ChangeDto>(Index(tenantId), "Change", projectId is null ? null : "projectId.keyword", projectId, ascending: false, size: size);

    public async Task<(bool Success, long Count)> TryCountInvitationsByAsync(string workspaceId, string invitedBy, DateTime since)
    {
        try
        {
            var response = await Client.CountAsync<InvitationDto>(c => c
                .Indices(RegistrationsIndex)
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value("Invitation")),
                    m => m.Term(t => t.Field("workspaceId.keyword").Value(workspaceId.Trim().ToLowerInvariant())),
                    m => m.Term(t => t.Field("invitedBy.keyword").Value(invitedBy.Trim().ToLowerInvariant())),
                    m => m.Range(r => r.Date(dr => dr.Field("createdAt").Gte(since)))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, 0);
                logger.LogError("Invitation count failed in {Index}: HTTP {Status}", RegistrationsIndex, response.ApiCallDetails?.HttpStatusCode);
                return (false, 0);
            }
            return (true, response.Count);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error counting invitations in {Index}", RegistrationsIndex);
            return (false, 0);
        }
    }

    public async Task<(bool Success, InvitationDto[] Invitations)> TryGetUnsentInvitationsAsync(DateTime now, int size)
    {
        // Every condition in the search itself: an invitation never answered stays pending after it is emailed or expires, so a
        // page of "pending" filtered afterwards would fill with those and hide the ones still to send (#96 review).
        try
        {
            var response = await Client.SearchAsync<InvitationDto>(s => s
                .Indices(RegistrationsIndex)
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Asc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b
                    .Must(
                        m => m.Term(t => t.Field("docType.keyword").Value("Invitation")),
                        m => m.Term(t => t.Field("status.keyword").Value("pending")),
                        m => m.Exists(e => e.Field("workspaceId")),
                        m => m.Range(r => r.Date(dr => dr.Field("expiresAt").Gt(now))))
                    .MustNot(
                        n => n.Exists(e => e.Field("emailedAt")),
                        n => n.Exists(e => e.Field("emailError"))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Unsent invitations search failed in {Index}: HTTP {Status}", RegistrationsIndex, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.Where(i => i.IsWaiting(now) && i.EmailedAt is null && i.EmailError is null && !string.IsNullOrWhiteSpace(i.WorkspaceId)).ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error searching unsent invitations in {Index}", RegistrationsIndex);
            return (false, []);
        }
    }

    /// <summary>The documents of one DocType in one index, optionally narrowed by one or two keyword fields, by createdAt; a missing index is an empty list.</summary>
    private async Task<(bool Success, T[] Docs)> SearchDocsAsync<T>(string index, string docType, string? field, string? value, bool ascending, int size,
        (string Field, string Value)? also = null) where T : class
    {
        try
        {
            var must = new List<Action<QueryDescriptor<T>>> { m => m.Term(t => t.Field("docType.keyword").Value(docType)) };
            if (field is not null) must.Add(m => m.Term(t => t.Field(field).Value(value ?? string.Empty)));
            if (also is { } and) must.Add(m => m.Term(t => t.Field(and.Field).Value(and.Value)));
            var response = await Client.SearchAsync<T>(s => s
                .Indices(index)
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(ascending ? SortOrder.Asc : SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Must(must.ToArray()))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("{DocType} search failed in {Index}: HTTP {Status}", docType, index, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error searching {DocType} in {Index}", docType, index);
            return (false, []);
        }
    }

    // ── shares (Synion.Accounting's Sharing projection, 2026-09-15): a real-time GET per guest request, a search for the owner's list ──

    public async Task<(bool Success, ShareDto? Share)> TryGetShareAsync(string tenantId, string shareId)
    {
        try
        {
            var response = await Client.GetAsync<ShareDto>(shareId, d => d.Index(Index(tenantId)));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Share read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = OfType(response.Found ? response.Source : null, "Share", s => s.DocType);
            if (doc is not null && !string.IsNullOrWhiteSpace(doc.TenantId) && !string.Equals(doc.TenantId, tenantId, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogError("Share in index of tenant {TenantId} names another tenant — refusing to serve it", tenantId);
                return (true, null);
            }
            return (true, doc);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetShareAsync), tenantId);
            return (false, null);
        }
    }

    public async Task<(bool Success, ShareDto[] Shares)> TryGetSharesAsync(string tenantId, string? projectId, int size, string? productionId = null, string? kind = null)
    {
        try
        {
            var must = new List<Action<QueryDescriptor<ShareDto>>> { m => m.Term(t => t.Field("docType.keyword").Value("Share")) };
            if (projectId is not null) must.Add(m => m.Term(t => t.Field("projectId.keyword").Value(projectId)));
            if (productionId is not null) must.Add(m => m.Term(t => t.Field("productionId.keyword").Value(productionId)));
            // A project share written before kinds existed carries none: "project" is a share that SAYS project or says nothing.
            // Never "not one of the others": a kind added later would be listed as a project's (Copilot review, 2026-10-04).
            if (kind == ShareKinds.Production) must.Add(m => m.Term(t => t.Field("kind.keyword").Value(ShareKinds.Production)));
            else if (kind == ShareKinds.Storyboard) must.Add(m => m.Term(t => t.Field("kind.keyword").Value(ShareKinds.Storyboard)));
            else if (kind == ShareKinds.Project)
                must.Add(m => m.Bool(b => b
                    .Should(
                        s => s.Term(t => t.Field("kind.keyword").Value(ShareKinds.Project)),
                        s => s.Bool(n => n.MustNot(x => x.Exists(e => e.Field("kind")))))
                    .MinimumShouldMatch(1)));
            var response = await Client.SearchAsync<ShareDto>(s => s
                .Indices(Index(tenantId))
                .Size(size)
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)))
                .Query(q => q.Bool(b => b.Must(must.ToArray()))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("Shares read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetSharesAsync), tenantId);
            return (false, []);
        }
    }

    // ── video links (2026-10-01): the key's lookup half leads from the platform's partition; the newest ready render is what plays ──

    public async Task<(bool Success, ShareLinkDto? Link)> TryGetShareLinkAsync(string linkId)
    {
        try
        {
            var response = await Client.GetAsync<ShareLinkDto>(linkId, d => d.Index(RegistrationsIndex));
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
            if (!response.IsValidResponse)
            {
                logger.LogError("Share link read failed: HTTP {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            return (true, OfType(response.Found ? response.Source : null, "ShareLink", l => l.DocType));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetShareLinkAsync));
            return (false, null);
        }
    }

    public async Task<(bool Success, AssetDto? Render)> TryGetNewestRenderAsync(string tenantId, string productionId)
    {
        try
        {
            var response = await Client.SearchAsync<AssetDto>(s => s
                .Indices(Index(tenantId))
                .Size(1)
                .Sort([
                    new SortOptions { Field = new FieldSort { Field = "readyAt", Order = SortOrder.Desc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } },
                    new SortOptions { Field = new FieldSort { Field = "createdAt", Order = SortOrder.Desc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } }])
                .Query(q => q.Bool(b => b
                    .Must(
                        m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                        m => m.Term(t => t.Field("kind.keyword").Value("render")),
                        m => m.Term(t => t.Field("status.keyword").Value("ready")),
                        m => m.Term(t => t.Field("productionId.keyword").Value(productionId)))
                    .MustNot(n => n.Exists(e => e.Field("purgedAt"))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
                logger.LogError("Newest render read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            return (true, response.Documents.FirstOrDefault());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetNewestRenderAsync), tenantId);
            return (false, null);
        }
    }

    // ── storyboards (2026-10-04): the newest ready one a link shows, the day's count, the storyboard process manager's work list ──

    public async Task<(bool Success, AssetDto? Storyboard)> TryGetNewestStoryboardAsync(string tenantId, string productionId)
    {
        try
        {
            var response = await Client.SearchAsync<AssetDto>(s => s
                .Indices(Index(tenantId))
                .Size(1)
                .Sort([
                    new SortOptions { Field = new FieldSort { Field = "readyAt", Order = SortOrder.Desc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } },
                    new SortOptions { Field = new FieldSort { Field = "createdAt", Order = SortOrder.Desc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } }])
                .Query(q => q.Bool(b => b
                    .Must(
                        m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                        m => m.Term(t => t.Field("kind.keyword").Value("storyboard")),
                        m => m.Term(t => t.Field("status.keyword").Value("ready")),
                        m => m.Term(t => t.Field("productionId.keyword").Value(productionId)))
                    // A film's keyframes (2026-10-08) are made FROM a board (sourceAssetId names it): never the board a link shows.
                    .MustNot(n => n.Exists(e => e.Field("purgedAt")), n => n.Exists(e => e.Field("sourceAssetId"))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
                logger.LogError("Newest storyboard read failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            return (true, response.Documents.FirstOrDefault());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryGetNewestStoryboardAsync), tenantId);
            return (false, null);
        }
    }

    public async Task<(bool Success, long Count)> TryCountStoryboardsAsync(string tenantId, DateTime createdAfter, IReadOnlyCollection<string>? besides = null)
    {
        var held = (besides ?? []).Select(id => new global::Elastic.Clients.Elasticsearch.Id(id)).ToArray();
        try
        {
            var response = await Client.CountAsync<AssetDto>(c => c
                .Indices(Index(tenantId))
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                    m => m.Term(t => t.Field("kind.keyword").Value("storyboard")),
                    m => m.Range(r => r.Date(dr => dr.Field("createdAt").Gte(createdAfter))))
                    // A version that drew nothing (2026-10-09: a change of words, a move or a removal) is not one of the day's boards; the
                    // boards the edge holds are counted by the edge, shown here or not.
                    .MustNot(n => n.Term(t => t.Field("drawsNothing").Value(true)), n => n.Ids(i => i.Values(new global::Elastic.Clients.Elasticsearch.Ids(held)))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, 0);
                logger.LogError("Storyboard count failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, 0);
            }
            return (true, response.Count);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryCountStoryboardsAsync), tenantId);
            return (false, 0);
        }
    }

    /// <summary>The most pages of pending storyboards one work list reads: past it, the list is what was found so far.</summary>
    internal const int StoryboardWorkListPages = 10;

    /// <summary>
    /// The work list's loop, apart from the store so the fake reader runs the same one: pages of <paramref name="size"/> pending
    /// storyboards, oldest first, keeping the supervised, until <paramref name="size"/> are held, a page comes back short (the
    /// store has no more) or <see cref="StoryboardWorkListPages"/> were read. A page that could not be read (null) fails the read.
    /// </summary>
    internal static Task<(bool Success, AssetDto[] Storyboards)> SupervisedStoryboardsAsync(int size, Func<Task<AssetDto[]?>> nextPage) =>
        SupervisedAsync(size, nextPage, a => a.Storyboard is { Supervised: true });

    /// <summary>The supervised ones of the pending pages, as many pages as it takes (a film's are read the same way, 2026-10-08).</summary>
    internal static async Task<(bool Success, AssetDto[] Assets)> SupervisedAsync(int size, Func<Task<AssetDto[]?>> nextPage, Func<AssetDto, bool> isSupervised)
    {
        var supervised = new List<AssetDto>();
        for (var page = 0; page < StoryboardWorkListPages && supervised.Count < size; page++)
        {
            var pending = await nextPage();
            if (pending is null) return (false, []);
            supervised.AddRange(pending.Where(isSupervised));
            if (pending.Length < size) break;
        }
        return (true, supervised.Take(size).ToArray());
    }

    public async Task<(bool Success, AssetDto[] Films)> TryGetFilmsInShootingAsync(int size)
    {
        var pattern = $"*-{settings.PlatformElasticSearchIndex}";
        try
        {
            IReadOnlyCollection<FieldValue>? after = null;
            return await SupervisedAsync(size, async () =>
            {
                var response = await Client.SearchAsync<AssetDto>(s =>
                {
                    s.Indices(pattern)
                     .IgnoreUnavailable(true)
                     .Size(size)
                     .Sort(
                     [
                         new SortOptions { Field = new FieldSort { Field = "createdAt", Order = SortOrder.Asc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } },
                         new SortOptions { Field = new FieldSort { Field = "id.keyword", Order = SortOrder.Asc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Keyword } }
                     ])
                     .Query(q => q.Bool(b => b
                         .Must(
                             m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                             m => m.Term(t => t.Field("kind.keyword").Value("film")),
                             m => m.Term(t => t.Field("status.keyword").Value("pending")))
                         .MustNot(n => n.Exists(e => e.Field("purgedAt")))));
                    if (after is not null) s.SearchAfter(after.ToArray());
                });
                if (!response.IsValidResponse)
                {
                    logger.LogError("Films in shooting read failed in {Pattern}: HTTP {Status}", pattern, response.ApiCallDetails?.HttpStatusCode);
                    return null;
                }
                after = response.Hits.LastOrDefault()?.Sort;
                return response.Documents.ToArray();
            }, a => a.Film is { Supervised: true });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetFilmsInShootingAsync));
            return (false, []);
        }
    }

    public async Task<(bool Success, AssetDto[] Assets)> TryGetAssetsForProductionsAsync(string kind, int size, DateTime readyAfter)
    {
        // Every tenant's partition, as the other work lists: the recordings (rehearsals) asked for a production, READY since readyAfter (a
        // day's, so the scan stays small), newest first. One page: a production goes on from its newest, and a day holds few.
        var pattern = $"*-{settings.PlatformElasticSearchIndex}";
        try
        {
            var response = await Client.SearchAsync<AssetDto>(s => s
                .Indices(pattern)
                .IgnoreUnavailable(true)
                .Size(size)
                .Sort(
                [
                    new SortOptions { Field = new FieldSort { Field = "readyAt", Order = SortOrder.Desc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } },
                    new SortOptions { Field = new FieldSort { Field = "id.keyword", Order = SortOrder.Asc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Keyword } }
                ])
                .Query(q => q.Bool(b => b
                    .Must(
                        m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                        m => m.Term(t => t.Field("kind.keyword").Value(kind)),
                        m => m.Term(t => t.Field("status.keyword").Value("ready")),
                        m => m.Exists(e => e.Field("forProductionId")),
                        m => m.Range(r => r.Date(dr => dr.Field("readyAt").Gte(readyAfter))))
                    .MustNot(n => n.Exists(e => e.Field("purgedAt"))))));
            if (!response.IsValidResponse)
            {
                logger.LogError("{Kind} assets for productions read failed in {Pattern}: HTTP {Status}", kind, pattern, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetAssetsForProductionsAsync));
            return (false, []);
        }
    }

    public async Task<(bool Success, AssetDto[] Boards)> TryGetBoardsInFilmFlowAsync(int size, DateTime after)
    {
        // Every tenant's partition, as the other work lists: the READY storyboards ready or wanted since `after` (a day's, so the scan stays
        // small however many boards the store holds; a board drawn days ago whose film was wanted today is in it by its filmWantedAt), the wish
        // read from the flat StoryboardJson after the store cut the page (as Supervised is). NEWEST first.
        var pattern = $"*-{settings.PlatformElasticSearchIndex}";
        try
        {
            IReadOnlyCollection<FieldValue>? page = null;
            var (ok, wanted) = await SupervisedAsync(size, async () =>
            {
                var response = await Client.SearchAsync<AssetDto>(s =>
                {
                    s.Indices(pattern)
                     .IgnoreUnavailable(true)
                     .Size(size)
                     .Sort(
                     [
                         new SortOptions { Field = new FieldSort { Field = "readyAt", Order = SortOrder.Desc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } },
                         new SortOptions { Field = new FieldSort { Field = "id.keyword", Order = SortOrder.Asc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Keyword } }
                     ])
                     .Query(q => q.Bool(b => b
                         .Must(
                             m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                             m => m.Term(t => t.Field("kind.keyword").Value("storyboard")),
                             m => m.Term(t => t.Field("status.keyword").Value("ready")),
                             m => m.Bool(o => o.Should(
                                 sh => sh.Range(r => r.Date(dr => dr.Field("readyAt").Gte(after))),
                                 sh => sh.Range(r => r.Date(dr => dr.Field("filmWantedAt").Gte(after)))).MinimumShouldMatch(1)))
                         .MustNot(n => n.Exists(e => e.Field("purgedAt")))));
                    if (page is not null) s.SearchAfter(page.ToArray());
                });
                if (!response.IsValidResponse)
                {
                    logger.LogError("Boards in the film lane read failed in {Pattern}: HTTP {Status}", pattern, response.ApiCallDetails?.HttpStatusCode);
                    return null;
                }
                page = response.Hits.LastOrDefault()?.Sort;
                return response.Documents.ToArray();
            }, a => a.Storyboard is { KeyframesWanted: true } or { FilmWanted: true });
            return ok ? (true, wanted) : (false, []);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetBoardsInFilmFlowAsync));
            return (false, []);
        }
    }

    public async Task<(bool Success, long Count)> TryCountFilmsAsync(string tenantId, DateTime createdAfter)
    {
        try
        {
            var response = await Client.CountAsync<AssetDto>(c => c
                .Indices(Index(tenantId))
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                    m => m.Term(t => t.Field("kind.keyword").Value("film")),
                    m => m.Range(r => r.Date(dr => dr.Field("createdAt").Gte(createdAfter)))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, 0);
                logger.LogError("Film count failed for tenant {TenantId}: HTTP {Status}", tenantId, response.ApiCallDetails?.HttpStatusCode);
                return (false, 0);
            }
            return (true, response.Count);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method} for tenant {TenantId}", nameof(TryCountFilmsAsync), tenantId);
            return (false, 0);
        }
    }

    public async Task<(bool Success, AssetDto[] Storyboards)> TryGetStoryboardsInDesignAsync(int size)
    {
        // Every tenant's partition at once, as the janitor's lists. "Supervised" lives inside the flat StoryboardJson, so it is
        // read here rather than in the query — AFTER the store cut the page, so one page is not the work list: unsupervised
        // boards at its head would hide the supervised ones behind them (Copilot review, 2026-10-04). The pages go on, each
        // after the last row of the one before.
        var pattern = $"*-{settings.PlatformElasticSearchIndex}";
        try
        {
            IReadOnlyCollection<FieldValue>? after = null;
            return await SupervisedStoryboardsAsync(size, async () =>
            {
                var response = await Client.SearchAsync<AssetDto>(s =>
                {
                    s.Indices(pattern)
                     .IgnoreUnavailable(true)
                     .Size(size)
                     .Sort(
                     [
                         new SortOptions { Field = new FieldSort { Field = "createdAt", Order = SortOrder.Asc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } },
                         new SortOptions { Field = new FieldSort { Field = "id.keyword", Order = SortOrder.Asc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Keyword } }
                     ])
                     .Query(q => q.Bool(b => b
                         .Must(
                             m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                             m => m.Term(t => t.Field("kind.keyword").Value("storyboard")),
                             m => m.Term(t => t.Field("status.keyword").Value("pending")))
                         .MustNot(n => n.Exists(e => e.Field("purgedAt")))));
                    if (after is not null) s.SearchAfter(after.ToArray());
                });
                if (!response.IsValidResponse)
                {
                    logger.LogError("Storyboards in design read failed in {Pattern}: HTTP {Status}", pattern, response.ApiCallDetails?.HttpStatusCode);
                    return null;
                }
                after = response.Hits.LastOrDefault()?.Sort;
                return response.Documents.ToArray();
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetStoryboardsInDesignAsync));
            return (false, []);
        }
    }

    public async Task<(bool Success, AssetDto[] Renders)> TryGetRendersWithoutPosterAsync(DateTime olderThan, int size)
    {
        var pattern = $"*-{settings.PlatformElasticSearchIndex}";
        try
        {
            // A closed account's renders are dated for removal at the close; one that lands after it carries no date, and
            // nobody is left to share it. The ACCOUNT is asked, not the row, as the words' list does.
            var closedAccounts = await Client.SearchAsync<UserProfile>(s => s
                .Indices(pattern).IgnoreUnavailable(true).Size(4000)
                .Query(q => q.Bool(b => b.Must(
                    m => m.Term(t => t.Field("docType.keyword").Value("UserProfile")),
                    m => m.Exists(e => e.Field("closedAt"))))));
            if (!closedAccounts.IsValidResponse) { LogUnusedFailure(pattern, closedAccounts.ApiCallDetails?.HttpStatusCode, "closed accounts"); return (false, []); }
            var gone = closedAccounts.Documents.Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Every exclusion is IN the query (Copilot review, 2026-10-01): filtered after a capped page, a run whose oldest rows were
            // all excluded saw the same rows every night and never reached the eligible ones behind them.
            var closed = new TermsQueryField(gone.Select(id => FieldValue.String(id)).ToArray());
            var renders = await Client.SearchAsync<AssetDto>(s => s
                .Indices(pattern).IgnoreUnavailable(true)
                .Size(size)
                .Sort([new SortOptions { Field = new FieldSort { Field = "createdAt", Order = SortOrder.Asc, UnmappedType = global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date } }])
                .Query(q => q.Bool(b => b
                    .Must(
                        m => m.Term(t => t.Field("docType.keyword").Value("Asset")),
                        m => m.Term(t => t.Field("kind.keyword").Value("render")),
                        m => m.Term(t => t.Field("status.keyword").Value("ready")),
                        m => m.Range(r => r.Date(dr => dr.Field("createdAt").Lt(olderThan))),
                        m => m.Exists(e => e.Field("projectId")),
                        m => m.Exists(e => e.Field("storageKey")))
                    .MustNot(
                        n => n.Exists(e => e.Field("purgedAt")),
                        n => n.Exists(e => e.Field("expiresAt")),
                        n => n.Exists(e => e.Field("posterStorageKey")),
                        n => n.Terms(t => t.Field("tenantId.keyword").Terms(closed))))));
            if (!renders.IsValidResponse) { LogUnusedFailure(pattern, renders.ApiCallDetails?.HttpStatusCode, "renders without a poster"); return (false, []); }

            return (true, renders.Documents.ToArray());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error in {Method}", nameof(TryGetRendersWithoutPosterAsync));
            return (false, []);
        }
    }
}
