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

    private static StoredObject ToObject(PlatformDocument d) => new(d.Name!, d.ObjectBytes ?? 0, DateTime.SpecifyKind(d.StoredAt ?? default, DateTimeKind.Utc), d.ObjectUpload ?? string.Empty);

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

    public Task<(bool Success, long OutputBytes)> TryGetOutputBytesAsync(string tenantId) =>
        SumAsync(tenantId, DocTypes.Order, OutputStates.Stored, "outputBytes");

    public async Task<(bool Success, IReadOnlyList<StoredOutput> Outputs)> TryListOutputsAsync(string tenantId, int limit)
    {
        try
        {
            // By placedAt, a date in every index: outputAt is text in one created before it was added, and Elasticsearch refuses to sort it (spec#344).
            var response = await Client.SearchAsync<PlatformDocument>(s => s.Indices(Index).IgnoreUnavailable(true).Size(Math.Clamp(limit, 1, Window))
                .Query(q => q.Bool(b => b.Filter(Term("partition.keyword", tenantId), Term("docType.keyword", DocTypes.Order), Term("outputState.keyword", OutputStates.Stored))))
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
                return new StoredOutput(d.Id, d.OutputBytes ?? 0, files, d.OutputFilesTruncated == true || files.Count < d.OutputFileCount);
            }).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The outputs search failed");
            return (false, []);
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
