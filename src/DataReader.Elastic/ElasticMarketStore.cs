using System.Text.Json.Nodes;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.QueryDsl;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.DataReader.Elastic;

/// <summary>
/// The orders and the nodes in the index Windlet.Synchroniser keeps (its README, "What Windlet.Api's data reader queries"),
/// folded from Windlet.Market's facts: an order stored under <c>{ordering account}:{order id}</c>, a node under
/// <c>{operator}:{node id}</c>. Every search filters on <c>docType.keyword</c>, and on <c>partition.keyword</c> where it is
/// held to one account; lists are sorted newest first by the index, never cut before they are sorted. A search lags a write
/// by a refresh: a key found by search is confirmed on the node's own document, as the account's is.
/// </summary>
public sealed class ElasticMarketStore(AppSettings settings, ILogger<ElasticMarketStore> logger) : IMarketStore
{
    /// <summary>The most a list reads in one search: the index's own window.</summary>
    public const int Window = 10_000;

    private ElasticsearchClient? _client;
    private ElasticsearchClient Client => _client ??= ElasticAccountStore.Create(settings);

    /// <summary>Over a client the caller made: the tests' over a fake Elasticsearch.</summary>
    internal ElasticMarketStore(AppSettings settings, ILogger<ElasticMarketStore> logger, ElasticsearchClient client) : this(settings, logger) => _client = client;

    private string Index => settings.PlatformElasticSearchIndex;

    public async Task<(bool Success, Order? Order)> TryGetOrderAsync(string orderId)
    {
        var (read, docs) = await SearchAsync("order", 2, null, [Term("docType.keyword", DocTypes.Order), Term("id.keyword", orderId)]);
        return (read, read ? docs.Select(ToOrder).FirstOrDefault() : null);
    }

    public async Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersAsync(string tenantId, string? phase, bool liveOnly, int limit)
    {
        var filters = new List<Action<QueryDescriptor<PlatformDocument>>> { Term("partition.keyword", tenantId), Term("docType.keyword", DocTypes.Order) };
        if (phase is not null) filters.Add(Term("phase.keyword", phase));
        var (read, docs) = await SearchAsync("orders", limit, "queuedAt", [.. filters], liveOnly ? Term("phase.keyword", "ended") : null);
        return (read, docs.Select(ToOrder).ToList());
    }

    public async Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersOnNodeAsync(string nodeId, int limit)
    {
        var (read, docs) = await SearchAsync("node's orders", limit, "queuedAt", [Term("docType.keyword", DocTypes.Order), Term("nodeId.keyword", nodeId)]);
        return (read, docs.Select(ToOrder).ToList());
    }

    public async Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetLivePlacedOrdersAsync()
    {
        var (read, docs) = await SearchAsync("placed orders", Window, "queuedAt", [Term("docType.keyword", DocTypes.Order), f => f.Exists(e => e.Field("nodeId"))], Term("phase.keyword", "ended"));
        return (read, docs.Select(ToOrder).ToList());
    }

    public async Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetNodesAsync(string tenantId)
    {
        var (read, docs) = await SearchAsync("nodes", Window, "registeredAt", [Term("partition.keyword", tenantId), Term("docType.keyword", DocTypes.Node)]);
        return (read, docs.Select(ToNode).OrderBy(n => n.Name, StringComparer.Ordinal).ToList());
    }

    public async Task<(bool Success, NodeRecord? Node)> TryGetNodeAsync(string tenantId, string name)
    {
        var (read, docs) = await SearchAsync("node", 2, null, [Term("partition.keyword", tenantId), Term("docType.keyword", DocTypes.Node), Term("name.keyword", name)]);
        return (read, read ? docs.Select(ToNode).FirstOrDefault() : null);
    }

    public async Task<(bool Success, NodeRecord? Node)> TryFindNodeByKeyHashAsync(string keyHash)
    {
        var (read, docs) = await SearchAsync("node key", 2, null, [Term("docType.keyword", DocTypes.Node), Term("keyHash.keyword", keyHash)]);
        if (!read) return (false, null);
        if (docs.Count != 1 || docs[0].Partition is not { Length: > 0 } partition) return (true, null);
        // The search lags a refresh behind the GET: the key is confirmed on the node's own document, as it stands now.
        try
        {
            var response = await Client.GetAsync<PlatformDocument>($"{partition}:{docs[0].Id}", g => g.Index(Index));
            if (!response.IsValidResponse && response.ApiCallDetails?.HttpStatusCode != 404)
            {
                logger.LogError("The node read failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var node = response.Found ? response.Source : null;
            return (true, node is { DocType: DocTypes.Node } && string.Equals(node.KeyHash, keyHash, StringComparison.Ordinal) ? ToNode(node) : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The node read failed");
            return (false, null);
        }
    }

    public async Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetKeyedNodesAsync()
    {
        var (read, docs) = await SearchAsync("keyed nodes", Window, "registeredAt", [Term("docType.keyword", DocTypes.Node), f => f.Exists(e => e.Field("keyHash"))]);
        return (read, docs.Select(ToNode).ToList());
    }

    private static Action<QueryDescriptor<PlatformDocument>> Term(string field, string value) => f => f.Term(t => t.Field(field).Value(value));

    /// <summary>One search, newest first by <paramref name="newestBy"/> when given. A 404 (no index yet) is an honest empty answer.</summary>
    private async Task<(bool Success, IReadOnlyList<PlatformDocument> Docs)> SearchAsync(string what, int size, string? newestBy,
        Action<QueryDescriptor<PlatformDocument>>[] filters, Action<QueryDescriptor<PlatformDocument>>? mustNot = null)
    {
        try
        {
            var response = await Client.SearchAsync<PlatformDocument>(s =>
            {
                s.Indices(Index).IgnoreUnavailable(true).Size(Math.Clamp(size, 1, Window))
                    .Query(q => q.Bool(b =>
                    {
                        b.Filter(filters);
                        if (mustNot is not null) b.MustNot(mustNot);
                    }));
                if (newestBy is not null)
                    s.Sort(so => so.Field(newestBy, f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date)));
            });
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("The {What} search failed: {Status}", what, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The {What} search failed", what);
            return (false, []);
        }
    }

    internal static Order ToOrder(PlatformDocument d) => new()
    {
        Id = d.Id,
        AccountId = d.Partition ?? d.TenantId ?? string.Empty,
        Cloud = d.Cloud ?? "windlet",
        Size = d.Size ?? string.Empty,
        Image = d.Image ?? string.Empty,
        DeadlineSeconds = d.DeadlineSeconds,
        PricePerSecond = d.PricePerSecond ?? 0,
        Currency = d.Currency ?? "EUR",
        Phase = d.Phase ?? OrderPhases.Queued,
        Attempt = d.Attempt ?? 1,
        QueuedAt = d.QueuedAt ?? d.CreatedAt ?? default,
        PlacedAt = d.PlacedAt,
        StartedAt = d.StartedAt,
        EndedAt = d.EndedAt,
        Outcome = d.Outcome,
        Reason = d.Reason,
        Job = d.Job,
        Node = d.NodeName,
        NodeId = d.NodeId,
        NodeTenantId = d.NodeTenantId,
        Device = d.Device,
        StoppingSince = d.StoppingSince
    };

    internal static NodeRecord ToNode(PlatformDocument d) => new()
    {
        Id = d.Id,
        Name = d.Name ?? string.Empty,
        AccountId = d.Partition ?? d.TenantId ?? string.Empty,
        KeyHash = d.KeyHash is { Length: > 0 } ? d.KeyHash : null,
        KeyCreatedAt = d.KeyCreatedAt,
        RegisteredAt = d.RegisteredAt ?? d.CreatedAt ?? default,
        State = d.State ?? NodeStates.Registered,
        Driver = d.Driver,
        ObservedAt = d.ObservedAt,
        Devices = Devices(d.DevicesJson)
    };

    private static JsonArray Devices(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonNode.Parse(json) as JsonArray ?? []; }
        catch (System.Text.Json.JsonException) { return []; }
    }
}
