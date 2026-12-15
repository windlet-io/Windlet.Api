using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.QueryDsl;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.DataReader.Elastic;

public sealed class ElasticStorageStore(AppSettings settings, ILogger<ElasticStorageStore> logger) : IStorageStore
{
    public const int Window = ElasticMarketStore.Window;

    private ElasticsearchClient? _client;
    private ElasticsearchClient Client => _client ??= ElasticAccountStore.Create(settings);

    internal ElasticStorageStore(AppSettings settings, ILogger<ElasticStorageStore> logger, ElasticsearchClient client) : this(settings, logger) => _client = client;

    private string Index => settings.PlatformElasticSearchIndex;

    private static Action<QueryDescriptor<PlatformDocument>> Term(string field, string value) => f => f.Term(t => t.Field(field).Value(value));

    public async Task<(bool Success, IReadOnlyList<StoredObject> Objects)> TryListObjectsAsync(string tenantId, string? prefix, string? after, int limit)
    {
        try
        {
            var response = await Client.SearchAsync<PlatformDocument>(s => s.Indices(Index).IgnoreUnavailable(true).Size(Math.Clamp(limit, 1, Window))
                .Query(q => q.Bool(b =>
                {
                    var filters = new List<Action<QueryDescriptor<PlatformDocument>>> { Term("partition.keyword", tenantId), Term("docType.keyword", DocTypes.StorageObject) };
                    if (prefix is not null) filters.Add(f => f.Prefix(p => p.Field("name.keyword").Value(prefix)));
                    if (after is not null) filters.Add(f => f.Range(r => r.Term(t => t.Field("name.keyword").Gt(after))));
                    b.Filter(filters.ToArray());
                }))
                .Sort(so => so.Field("name.keyword", f => f.Order(SortOrder.Asc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Keyword))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("The objects search failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().Where(d => d.Name is { Length: > 0 }).Select(ToObject).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The objects search failed");
            return (false, []);
        }
    }

    private static StoredObject ToObject(PlatformDocument d) => new(d.Name!, d.ObjectBytes ?? 0, DateTime.SpecifyKind(d.StoredAt ?? default, DateTimeKind.Utc), d.ObjectUpload ?? string.Empty, d.KeepDays, Utc(d.KeepUntil));

    private static DateTime? Utc(DateTime? at) => at is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    public async Task<(bool Success, StoredObject? Object)> TryGetObjectAsync(string tenantId, string key)
    {
        try
        {
            var response = await Client.SearchAsync<PlatformDocument>(s => s.Indices(Index).IgnoreUnavailable(true).Size(2)
                .Query(q => q.Bool(b => b.Filter(Term("partition.keyword", tenantId), Term("docType.keyword", DocTypes.StorageObject), Term("name.keyword", key)))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
                logger.LogError("The object search failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = response.Hits.Select(h => h.Source).OfType<PlatformDocument>().FirstOrDefault();
            return (true, doc is null ? null : ToObject(doc));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The object search failed");
            return (false, null);
        }
    }

    public Task<(bool Success, long ObjectBytes)> TryGetObjectBytesAsync(string tenantId) =>
        SumAsync(tenantId, DocTypes.StorageObject, null, "objectBytes");

    public async Task<(bool Success, long OrderBytes)> TryGetOrderBytesAsync(string tenantId)
    {
        var (outputsRead, outputBytes) = await SumAsync(tenantId, DocTypes.Order, OutputStates.Stored, "outputBytes");
        var (resultsRead, resultsBytes) = await SumAsync(tenantId, DocTypes.Order, null, "resultsBytes");
        return (outputsRead && resultsRead, outputBytes + resultsBytes);
    }

    public async Task<(bool Success, IReadOnlyList<StoredOutput> Outputs)> TryListOutputsAsync(string tenantId, int limit)
    {
        try
        {
            // By placedAt, a date in every index: outputAt is text in one created before it was added, and Elasticsearch refuses to sort it (Windlet.Ui#215).
            var response = await Client.SearchAsync<PlatformDocument>(s => s.Indices(Index).IgnoreUnavailable(true).Size(Math.Clamp(limit, 1, Window))
                .Query(q => q.Bool(b => b.Filter(Term("partition.keyword", tenantId), Term("docType.keyword", DocTypes.Order), Term("outputState.keyword", OutputStates.Stored))
                    .MustNot(m => m.Exists(e => e.Field("outputStore")))))
                .Sort(so => so.Field("placedAt", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("The outputs search failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().Select(d =>
            {
                var files = ElasticMarketStore.OutputFilesOf(d.OutputFilesJson);
                return new StoredOutput(d.Id, d.OutputBytes ?? 0, files, d.OutputFilesTruncated == true || files.Count < d.OutputFileCount, Utc(d.OutputAt ?? d.EndedAt), d.KeepDays, Utc(d.KeepUntil),
                    d.Image, ElasticMarketStore.Parse<List<string>>(d.ArgsJson), ElasticMarketStore.Parse<List<string>>(d.InputsJson), ElasticMarketStore.OutputNamesOf(d.OutputNamesJson), Utc(d.ResultsSetAt));
            }).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The outputs search failed");
            return (false, []);
        }
    }

    private const int FactsAsked = 1000;

    public static string ModelDocId(string model) =>
        "model:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(model))).ToLowerInvariant();

    public async Task<(bool Success, IReadOnlyList<ModelFact> Facts)> TryListModelFactsAsync(string tenantId, IReadOnlyCollection<string> models)
    {
        try
        {
            var facts = new List<ModelFact>();
            foreach (var batch in models.Distinct(StringComparer.Ordinal).Chunk(FactsAsked))
            {
                var response = await Client.SearchAsync<PlatformDocument>(s => s.Indices(Index).IgnoreUnavailable(true).Size(batch.Length)
                    .Query(q => q.Bool(b => b.Filter(Term("partition.keyword", tenantId), Term("docType.keyword", DocTypes.Model),
                        t => t.Terms(x => x.Field("id.keyword").Terms(new TermsQueryField(batch.Select(m => (FieldValue)ModelDocId(m)).ToArray())))))));
                if (!response.IsValidResponse)
                {
                    if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                    logger.LogError("The model facts search failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                    return (false, []);
                }
                facts.AddRange(response.Hits.Select(h => h.Source).OfType<PlatformDocument>().Where(d => d.Name is { Length: > 0 } && d.ModelAnchor is { Length: > 0 })
                    .Select(d => new ModelFact(d.Name!, d.ModelAnchor!, ElasticMarketStore.Parse<List<string>>(d.ModelTagsJson) ?? [], d.ModelName, d.ModelNamed == true)));
            }
            return (true, facts);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The model facts search failed");
            return (false, []);
        }
    }

    public async Task<(bool Success, IReadOnlyList<KeptItem> Items)> TryListKeptAsync(bool everything, IReadOnlyCollection<string> keeping, IReadOnlyCollection<string> keepingNothing, int most)
    {
        // No range and no sort on storedAt, outputAt or keepUntil: an index made before them maps them as text (Windlet.Ui#215), so what is due is worked out
        // by the caller, from at most most of each in no order.
        Action<QueryDescriptor<PlatformDocument>> Candidates(string docType, string? outputState)
        {
            return f => f.Bool(b =>
            {
                var filters = new List<Action<QueryDescriptor<PlatformDocument>>> { Term("docType.keyword", docType) };
                if (outputState is not null) filters.Add(Term("outputState.keyword", outputState));
                Action<QueryDescriptor<PlatformDocument>> Accounts(IReadOnlyCollection<string> named) => t => t.Terms(s => s.Field("partition.keyword").Terms(new TermsQueryField(named.Select(a => (FieldValue)a).ToArray())));
                Action<QueryDescriptor<PlatformDocument>> NoOwn(Action<QueryDescriptor<PlatformDocument>> accounts, bool but) => n => n.Bool(o =>
                {
                    if (but) o.MustNot(e => e.Exists(x => x.Field("keepDays")), e => e.Exists(x => x.Field("keepUntil")), accounts);
                    else o.MustNot(e => e.Exists(x => x.Field("keepDays")), e => e.Exists(x => x.Field("keepUntil"))).Filter(accounts);
                });
                filters.Add(k => k.Bool(o => o.MinimumShouldMatch(1).Should(
                    s => s.Exists(e => e.Field("keepUntil")),
                    s => s.Range(r => r.Number(n => n.Field("keepDays").Gt(0))),
                    everything ? NoOwn(Accounts(keepingNothing), but: true) : NoOwn(Accounts(keeping), but: false))));
                b.Filter(filters.ToArray());
                if (outputState is not null) b.MustNot(m => m.Exists(e => e.Field("outputStore")));
            });
        }
        async Task<(bool, IReadOnlyList<PlatformDocument>)> SearchAsync(string what, Action<QueryDescriptor<PlatformDocument>> query)
        {
            var response = await Client.SearchAsync<PlatformDocument>(s => s.Indices(Index).IgnoreUnavailable(true).Size(Math.Clamp(most, 1, Window)).Query(query));
            if (response.IsValidResponse) return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().ToList());
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
            logger.LogError("The {What} kept search failed: {Status}", what, response.ApiCallDetails?.HttpStatusCode);
            return (false, []);
        }
        try
        {
            var (objectsRead, objects) = await SearchAsync("objects", Candidates(DocTypes.StorageObject, null));
            var (outputsRead, outputs) = await SearchAsync("outputs", Candidates(DocTypes.Order, OutputStates.Stored));
            if (!objectsRead || !outputsRead) return (false, []);
            var items = objects.Where(d => d.Name is { Length: > 0 } && d.Partition is { Length: > 0 } && d.StoredAt is not null)
                .Select(d => new KeptItem(d.Partition!, d.Name, null, d.ObjectUpload ?? string.Empty, Utc(d.StoredAt)!.Value, d.KeepDays, Utc(d.KeepUntil)))
                .Concat(outputs.Where(d => d.Partition is { Length: > 0 } && (d.OutputAt ?? d.EndedAt) is not null)
                    .Select(d => new KeptItem(d.Partition!, null, d.Id, string.Empty, Utc(d.OutputAt ?? d.EndedAt)!.Value, d.KeepDays, Utc(d.KeepUntil))))
                .ToList();
            return (true, items);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The kept search failed");
            return (false, []);
        }
    }

    public async Task<(bool Success, IReadOnlyDictionary<string, string> Values)> TryGetAccountValuesAsync(string setting)
    {
        try
        {
            var response = await Client.SearchAsync<PlatformDocument>(s => s.Indices(Index).IgnoreUnavailable(true).Size(Window)
                .Query(q => q.Bool(b => b.Filter(Term("docType.keyword", DocTypes.TenantSetting), Term("name.keyword", setting)))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, new Dictionary<string, string>());
                logger.LogError("The account values search failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, new Dictionary<string, string>());
            }
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().Where(d => d.Partition is { Length: > 0 } && d.SettingValue is { Length: > 0 })
                .GroupBy(d => d.Partition!).ToDictionary(g => g.Key, g => g.First().SettingValue!));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The account values search failed");
            return (false, new Dictionary<string, string>());
        }
    }

    private async Task<(bool Success, long Bytes)> SumAsync(string tenantId, string docType, string? outputState, string field)
    {
        try
        {
            var response = await Client.SearchAsync<PlatformDocument>(s => s.Indices(Index).IgnoreUnavailable(true).Size(0)
                .Query(q => q.Bool(b =>
                {
                    var filters = new List<Action<QueryDescriptor<PlatformDocument>>> { Term("partition.keyword", tenantId), Term("docType.keyword", docType) };
                    if (outputState is not null) filters.Add(Term("outputState.keyword", outputState));
                    b.Filter(filters.ToArray());
                    if (outputState is not null) b.MustNot(m => m.Exists(e => e.Field("outputStore")));
                }))
                .Aggregations(a => a.Add("bytes", agg => agg.Sum(sum => sum.Field(field)))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, 0);
                logger.LogError("The storage usage search failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, 0);
            }
            return (true, (long)(response.Aggregations?.GetSum("bytes")?.Value ?? 0));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The storage usage search failed");
            return (false, 0);
        }
    }
}
