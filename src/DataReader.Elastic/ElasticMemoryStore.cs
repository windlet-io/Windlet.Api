using System.Globalization;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.QueryDsl;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.DataReader.Elastic;

/// <summary>
/// A workspace's memories (Windlet.Ui#277) as Windlet.Synchroniser folds them: <c>docType</c> Memory in the workspace's partition, oldest
/// first by <c>createdAt</c> then <c>id</c>. The cursor is the last memory's instant, to the millisecond the index keeps, and its id, so a
/// page goes on after it by a range rather than an offset.
/// </summary>
public sealed class ElasticMemoryStore(AppSettings settings, ILogger<ElasticMemoryStore> logger) : IMemoryStore
{
    private ElasticsearchClient? _client;
    private ElasticsearchClient Client => _client ??= ElasticAccountStore.Create(settings);

    internal ElasticMemoryStore(AppSettings settings, ILogger<ElasticMemoryStore> logger, ElasticsearchClient client) : this(settings, logger) => _client = client;

    private string Index => settings.PlatformElasticSearchIndex;

    private static Action<QueryDescriptor<PlatformDocument>> Term(string field, string value) => f => f.Term(t => t.Field(field).Value(value));

    public async Task<(bool Success, IReadOnlyList<Memory> Memories)> TryRecallAsync(string workspace, MemoryFilter filter, int limit)
    {
        try
        {
            var response = await Client.SearchAsync<PlatformDocument>(s => s.Indices(Index).IgnoreUnavailable(true).Size(Math.Clamp(limit, 1, ElasticMarketStore.Window))
                .Query(q => q.Bool(b => b.Filter(Filters(workspace, filter).ToArray())))
                .Sort(
                    so => so.Field("createdAt", f => f.Order(SortOrder.Asc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)),
                    so => so.Field("id.keyword", f => f.Order(SortOrder.Asc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Keyword))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("The memories search failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().Where(d => d.MemoryId is { Length: > 0 } && d.Id is { Length: > 0 }).Select(ToMemory).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The memories search failed");
            return (false, []);
        }
    }

    public async Task<(bool Success, IReadOnlyList<MemoryProject> Projects)> TryProjectsAsync(string workspace, int limit)
    {
        try
        {
            // One terms aggregation on the project, a live count under each; a refusal has no project, so it is in no bucket.
            var response = await Client.SearchAsync<PlatformDocument>(s => s.Indices(Index).IgnoreUnavailable(true).Size(0)
                .Query(q => q.Bool(b => b.Filter(Term("partition.keyword", workspace), Term("docType.keyword", DocTypes.Memory))))
                .Aggregations(a => a.Add("projects", agg => agg.Terms(t => t.Field("memoryProject.keyword").Size(Math.Clamp(limit, 1, 500)))
                    .Aggregations(sub => sub.Add("live", l => l.Filter(Term("status.keyword", "live")))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("The memory projects search failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            var buckets = response.Aggregations?.GetStringTerms("projects")?.Buckets ?? [];
            return (true, buckets.Select(b => new MemoryProject(b.Key.ToString(), b.DocCount, b.Aggregations.GetFilter("live")?.DocCount ?? 0)).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The memory projects search failed");
            return (false, []);
        }
    }

    private static List<Action<QueryDescriptor<PlatformDocument>>> Filters(string workspace, MemoryFilter filter)
    {
        var filters = new List<Action<QueryDescriptor<PlatformDocument>>> { Term("partition.keyword", workspace), Term("docType.keyword", DocTypes.Memory) };
        filters.Add(f => f.Terms(t => t.Field("status.keyword").Terms(new TermsQueryField(filter.Statuses.Select(x => (FieldValue)x).ToArray()))));
        if (filter.Project is { } project) filters.Add(Term("memoryProject.keyword", project));
        if (filter.Issue is { } issue) filters.Add(Term("memoryIssue.keyword", issue));
        if (filter.Kind is { } kind) filters.Add(Term("memoryKind.keyword", kind));
        // A tag is a slug, so it holds neither a bar nor a wildcard: matched whole between the bars.
        if (filter.Tag is { } tag) filters.Add(f => f.Wildcard(w => w.Field("memoryTags.keyword").Value($"*|{tag}|*")));
        if (Cursor(filter.After) is var (at, id))
            filters.Add(f => f.Bool(k => k.MinimumShouldMatch(1).Should(
                s => s.Range(r => r.Date(d => d.Field("createdAt").Gt(at))),
                s => s.Bool(both => both.Filter(
                    e => e.Range(r => r.Date(d => d.Field("createdAt").Gte(at).Lte(at))),
                    e => e.Range(r => r.Term(t => t.Field("id.keyword").Gt(id))))))));
        return filters;
    }

    /// <summary><c>{milliseconds since the epoch}_{id}</c>; anything else was not given by this store, and the caller's query refused it already.</summary>
    internal static (DateTime At, string Id)? Cursor(string? after)
    {
        if (after?.Split('_', 2) is not [var ms, var id] || id.Length == 0 || !long.TryParse(ms, NumberStyles.None, CultureInfo.InvariantCulture, out var millis)) return null;
        return (DateTime.UnixEpoch.AddMilliseconds(millis), id);
    }

    internal static string CursorOf(DateTime at, string id) =>
        $"{(long)(DateTime.SpecifyKind(at, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalMilliseconds}_{id}";

    private static Memory ToMemory(PlatformDocument d)
    {
        var created = DateTime.SpecifyKind(d.CreatedAt ?? d.Applies ?? default, DateTimeKind.Utc);
        return new Memory(d.MemoryId!, d.Status ?? "live", d.MemoryIssue ?? string.Empty, d.MemoryProject, d.MemoryKind, d.Message,
            d.MemoryTags is { Length: > 0 } bars ? bars.Split('|', StringSplitOptions.RemoveEmptyEntries) : [],
            ElasticMarketStore.Parse<List<string>>(d.MemoryChangeJson) ?? [], d.MemorySupersedes, d.MemorySupersededBy, d.MemoryReason, d.MemoryField,
            d.MemoryCommand, d.SenderId, d.SenderKind, d.SenderKeyLabel, created, DateTime.SpecifyKind(d.UpdatedAt ?? created, DateTimeKind.Utc), CursorOf(created, d.Id!));
    }
}
