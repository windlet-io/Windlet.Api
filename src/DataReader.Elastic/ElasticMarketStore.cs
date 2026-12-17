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
/// by a refresh: a key found by search is confirmed on the node's own document, as the account's is. A node's driver, devices and
/// when it was last heard are its latest readings, joined in from Windlet.Telemetry's index on the telemetry store by the node's id where they are
/// read (the menu, the board, get-nodes, get-node, get-account), never where only the node's key or state is.
/// </summary>
public sealed class ElasticMarketStore(AppSettings settings, ILogger<ElasticMarketStore> logger) : IMarketStore
{
    /// <summary>The most a list reads in one search: the index's own window.</summary>
    public const int Window = 10_000;

    private ElasticsearchClient? _client;
    private ElasticsearchClient Client => _client ??= ElasticAccountStore.Create(settings);
    private ElasticsearchClient? _telemetryClient;
    /// <summary>The telemetry store, where Windlet.Telemetry keeps each node's latest readings and its pulse.</summary>
    private ElasticsearchClient TelemetryClient => _telemetryClient ??= ElasticAccountStore.CreateTelemetry(settings);

    /// <summary>Over a client the caller made, both stores one: the tests' over a fake Elasticsearch.</summary>
    internal ElasticMarketStore(AppSettings settings, ILogger<ElasticMarketStore> logger, ElasticsearchClient client) : this(settings, logger) => _client = _telemetryClient = client;

    private string Index => settings.PlatformElasticSearchIndex;
    private string Telemetry => settings.TelemetryElasticSearchIndex;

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

    public async Task<(bool Success, long Live, long Queued)> TryCountLiveOrdersAsync(string tenantId)
    {
        try
        {
            // One search, so both counts are of the same moment: the queued are counted among the live it found.
            var response = await Client.SearchAsync<PlatformDocument>(s => s.Indices(Index).IgnoreUnavailable(true).Size(0)
                .TrackTotalHits(new global::Elastic.Clients.Elasticsearch.Core.Search.TrackHits(true))
                .Query(q => q.Bool(b => b.Filter(Term("partition.keyword", tenantId), Term("docType.keyword", DocTypes.Order)).MustNot(Term("phase.keyword", OrderPhases.Ended))))
                .Aggregations(a => a.Add("queued", agg => agg.Filter(Term("phase.keyword", OrderPhases.Queued)))));
            if (response.IsValidResponse) return (true, response.Total, response.Aggregations?.GetFilter("queued")?.DocCount ?? 0);
            if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, 0, 0);
            logger.LogError("The live orders count failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The live orders count failed");
        }
        return (false, 0, 0);
    }

    public async Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersOnNodeAsync(string nodeId, int limit)
    {
        var (read, docs) = await SearchAsync("node's orders", limit, "queuedAt", [Term("docType.keyword", DocTypes.Order), Term("nodeId.keyword", nodeId)]);
        return (read, docs.Select(ToOrder).ToList());
    }

    public async Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersRunOnNodeAsync(string nodeId, DateTime from, DateTime to, int limit)
    {
        var (read, docs) = await SearchAsync("node's orders in a window", limit, "startedAt",
            [Term("docType.keyword", DocTypes.Order), Term("nodeId.keyword", nodeId), f => f.Range(r => r.Date(d => d.Field("startedAt").Lte(to)))],
            f => f.Range(r => r.Date(d => d.Field("endedAt").Lt(from))));
        return (read, docs.Select(ToOrder).ToList());
    }

    public async Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetLivePlacedOrdersAsync()
    {
        var (read, docs) = await SearchAsync("placed orders", Window, "queuedAt", [Term("docType.keyword", DocTypes.Order), f => f.Exists(e => e.Field("nodeId"))], Term("phase.keyword", "ended"));
        return (read, docs.Select(ToOrder).ToList());
    }

    public async Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetPendingOutputOrdersAsync()
    {
        var (read, docs) = await SearchAsync("pending outputs", Window, "queuedAt", [Term("docType.keyword", DocTypes.Order), Term("outputState.keyword", OutputStates.Pending)]);
        return (read, docs.Select(ToOrder).ToList());
    }

    public async Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetUndrawnRunsAsync(int limit)
    {
        var (read, docs) = await SearchAsync("undrawn runs", limit, "endedAt",
            [Term("docType.keyword", DocTypes.Order), f => f.Range(r => r.Number(n => n.Field("billedMillionths").Gt(0)))],
            m => m.Exists(e => e.Field("drawnMillionths")));
        return (read, docs.Select(ToOrder).ToList());
    }

    public async Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetNodesAsync(string tenantId, bool withReadings = false)
    {
        var (read, docs) = await SearchAsync("nodes", Window, "registeredAt", [Term("partition.keyword", tenantId), Term("docType.keyword", DocTypes.Node)]);
        if (!read) return (false, []);
        var (heard, nodes) = withReadings ? await WithReadingsAsync(docs) : (true, docs.Select(ToNode).ToList());
        return (heard, nodes.OrderBy(n => n.Name, StringComparer.Ordinal).ToList());
    }

    public async Task<(bool Success, NodeRecord? Node)> TryGetNodeAsync(string tenantId, string name, bool withReadings = false)
    {
        var (read, docs) = await SearchAsync("node", 2, null, [Term("partition.keyword", tenantId), Term("docType.keyword", DocTypes.Node), Term("name.keyword", name)]);
        if (!read) return (false, null);
        if (!withReadings) return (true, docs.Select(ToNode).FirstOrDefault());
        var (heard, nodes) = await WithReadingsAsync(docs.Take(1).ToList());
        return (heard, nodes.FirstOrDefault());
    }

    public async Task<(bool Success, NodeRecord? Node)> TryGetNodeByIdAsync(string nodeId, bool withReadings = false)
    {
        var (read, docs) = await SearchAsync("node by id", 2, null, [Term("docType.keyword", DocTypes.Node), Term("id.keyword", nodeId)]);
        if (!read) return (false, null);
        if (!withReadings) return (true, docs.Select(ToNode).FirstOrDefault());
        var (heard, nodes) = await WithReadingsAsync(docs.Take(1).ToList());
        return (heard, nodes.FirstOrDefault());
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
        return read ? await WithReadingsAsync(docs) : (false, []);
    }

    public async Task<bool> RefreshAsync()
    {
        try
        {
            var response = await Client.Indices.RefreshAsync(Index);
            if (response.IsValidResponse || response.ApiCallDetails?.HttpStatusCode == 404) return true;
            logger.LogError("The platform index's refresh failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
            return false;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The platform index's refresh failed");
            return false;
        }
    }

    public async Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetLiveOrdersAsync()
    {
        var (read, docs) = await SearchAsync("live orders", Window, "queuedAt", [Term("docType.keyword", DocTypes.Order)], Term("phase.keyword", "ended"));
        return (read, docs.Select(ToOrder).Reverse().ToList());
    }

    public async Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetAllNodesAsync()
    {
        var (read, docs) = await SearchAsync("every node", Window, "registeredAt", [Term("docType.keyword", DocTypes.Node)]);
        return read ? await WithReadingsAsync(docs) : (false, []);
    }

    public async Task<(bool Success, TelemetryPulse? Pulse)> TryGetTelemetryPulseAsync()
    {
        try
        {
            var response = await TelemetryClient.GetAsync<TelemetryDocument>(TelemetryDocument.PulseId, g => g.Index(Telemetry));
            if (!response.IsValidResponse && response.ApiCallDetails?.HttpStatusCode != 404)
            {
                logger.LogError("The telemetry's pulse read failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            return (true, response.Found && response.Source?.PulseAt is { } at ? new TelemetryPulse(DateTime.SpecifyKind(at, DateTimeKind.Utc), response.Source.CaughtUp == true) : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The telemetry's pulse read failed");
            return (false, null);
        }
    }

    /// <summary>
    /// The nodes with their latest readings joined in from the telemetry's index, by id: a node never heard has none. A telemetry
    /// that does not answer fails the read, as the index would (a node's devices are what placement and the menu read).
    /// </summary>
    private async Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> WithReadingsAsync(IReadOnlyList<PlatformDocument> docs)
    {
        var nodes = docs.Select(ToNode).ToList();
        if (nodes.Count == 0) return (true, nodes);
        try
        {
            var response = await TelemetryClient.SearchAsync<TelemetryDocument>(s => s.Indices(Telemetry).IgnoreUnavailable(true).Size(nodes.Count)
                .Query(q => q.Ids(i => i.Values(new Ids(nodes.Select(n => new Id(n.Id)))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, nodes);
                logger.LogError("The readings search failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            var readings = response.Hits.Where(h => h.Source is not null).ToDictionary(h => h.Id!, h => h.Source!, StringComparer.Ordinal);
            foreach (var node in nodes)
                if (readings.TryGetValue(node.Id, out var r)) WithReadings(node, r);
            return (true, nodes);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The readings search failed");
            return (false, []);
        }
    }

    internal static void WithReadings(NodeRecord node, TelemetryDocument readings)
    {
        node.Driver = readings.Driver;
        node.ObservedAt = readings.ReceivedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null;
        node.Devices = Devices(readings.DevicesJson);
        node.SettingsSaid = SettingsSaid(readings.SettingsJson);
        node.HostMemoryBytes = readings.HostMemoryBytes;
        node.Build = readings.Build;
        node.DownloadBytesPerSecond = readings.DownloadBytesPerSecond;
        node.DownloadMeasuredAt = readings.DownloadMeasuredAt is { } measured ? DateTime.SpecifyKind(measured, DateTimeKind.Utc) : null;
        node.LinkMbps = readings.LinkMbps;
        node.FreeDiskBytes = readings.FreeDiskBytes;
        node.ImageBoundBytes = readings.ImageBoundBytes;
        node.ImageRoomBytes = readings.ImageRoomBytes;
        node.Draining = readings.Draining == true;
        node.JobNetwork = readings.JobNetwork == true;
        node.JobPort = readings.JobPort == true;
        node.JobLand = readings.JobLand == true;
        node.Contract = readings.Contract;
        node.FailedBuild = readings.FailedBuild;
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
        Asked = d.Asked,
        Accepted = Parse<List<AcceptedOffer>>(d.AcceptedJson) ?? [],
        Offer = d.Offer,
        Model = d.Model,
        OrderedBy = d.SenderId,
        OrderedByKind = d.SenderKind,
        OrderedByKey = d.SenderKey,
        OrderedByKeyLabel = d.SenderKeyLabel,
        Image = d.Image ?? string.Empty,
        Args = Parse<List<string>>(d.ArgsJson) ?? [],
        DeadlineSeconds = d.DeadlineSeconds,
        PricePerSecond = d.PricePerSecond ?? 0,
        Currency = d.Currency ?? "EUR",
        MemoryBytes = d.MemoryBytes ?? 0,
        ComputeApi = d.ComputeApi ?? string.Empty,
        ComputeVersion = d.ComputeVersion,
        HostMemoryBytes = d.HostMemoryBytes,
        DiskBytes = d.DiskBytes,
        ImageBytes = d.ImageBytes,
        Name = d.OrderName,
        HeldToNode = d.HeldToNode,
        Network = d.Network,
        Land = d.Land == true,
        LandedCount = d.LandedCount ?? 0,
        ExitCode = d.ExitCode,
        LandedBytes = d.LandedBytes ?? 0,
        LandedStore = d.LandedStore,
        Sites = Parse<List<string>>(d.SitesJson) ?? [],
        Port = d.Port,
        Endpoint = d.Endpoint,
        ListeningAt = d.ListeningAt,
        Inputs = Parse<List<string>>(d.InputsJson) ?? [],
        ResolvedInputs = Parse<List<InputObject>>(d.ResolvedInputsJson) ?? [],
        OutputState = d.OutputState,
        OutputBytes = d.OutputBytes,
        OutputFileCount = d.OutputFileCount,
        OutputArchive = d.OutputArchive,
        OutputStore = d.OutputStore,
        OutputSha256 = d.OutputSha256,
        OutputFiles = OutputFilesOf(d.OutputFilesJson),
        OutputNames = OutputNamesOf(d.OutputNamesJson),
        OutputFilesTruncated = d.OutputFilesTruncated == true,
        OutputSeconds = d.OutputSeconds,
        OutputReason = d.OutputReason,
        OutputAt = d.OutputAt is { } outputAt ? DateTime.SpecifyKind(outputAt, DateTimeKind.Utc) : null,
        KeepDays = d.KeepDays,
        KeepUntil = d.KeepUntil is { } keepUntil ? DateTime.SpecifyKind(keepUntil, DateTimeKind.Utc) : null,
        ResultsBytes = d.ResultsBytes,
        ResultsSetAt = d.ResultsSetAt is { } resultsSetAt ? DateTime.SpecifyKind(resultsSetAt, DateTimeKind.Utc) : null,
        Phase = d.Phase ?? OrderPhases.Queued,
        Attempt = d.Attempt ?? 1,
        Attempts = Parse<List<OrderAttempt>>(d.AttemptsJson) ?? [],
        QueuedAt = d.QueuedAt ?? d.CreatedAt ?? default,
        RequeuedAt = d.RequeuedAt,
        PlacedAt = d.PlacedAt,
        StartedAt = d.StartedAt,
        EndedAt = d.EndedAt,
        MeteredSeconds = d.MeteredSeconds,
        BilledSeconds = d.BilledSeconds,
        BilledMillionths = d.BilledMillionths,
        MeteredCause = d.MeteredCause,
        DrawnMillionths = d.DrawnMillionths,
        Outcome = d.Outcome,
        Reason = d.Reason,
        Job = d.Job,
        Node = d.NodeName,
        NodeId = d.NodeId,
        NodeTenantId = d.NodeTenantId,
        Device = d.Device,
        StoppingSince = d.StoppingSince
    };

    private static readonly System.Text.Json.JsonSerializerOptions Lenient = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The files an order's node listed in its output, as its document keeps them.</summary>
    internal static List<OutputFile> OutputFilesOf(string? json) => Parse<List<OutputFile>>(json) ?? [];

    internal static List<OutputName> OutputNamesOf(string? json) => Parse<List<OutputName>>(json) ?? [];

    internal static T? Parse<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<T>(json, Lenient); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    internal static NodeRecord ToNode(PlatformDocument d) => new()
    {
        Id = d.Id,
        Name = d.Name ?? string.Empty,
        AccountId = d.Partition ?? d.TenantId ?? string.Empty,
        KeyHash = d.KeyHash is { Length: > 0 } ? d.KeyHash : null,
        KeyCreatedAt = d.KeyCreatedAt,
        KeyRevokedAt = d.KeyRevokedAt,
        KeyLabel = d.KeyLabel,
        Settings = NodeSettingsOf(d.NodeSettingsJson),
        RegisteredAt = d.RegisteredAt ?? d.CreatedAt ?? default,
        State = d.State ?? NodeStates.Registered,
        Status = d.Status is { Length: > 0 } ? d.Status : null,
        TokenHash = d.TokenHash is { Length: > 0 } ? d.TokenHash : null,
        ExpiresAt = d.ExpiresAt,
        OnboardedAt = d.OnboardedAt,
        BroughtOnBy = d.BroughtOnBy is { Length: > 0 } ? d.BroughtOnBy : null,
        RetiredAt = d.RetiredAt,
        IdleSince = d.IdleSince
    };

    /// <summary>What the node's account set; null when the document cannot be read, so the node is told nothing rather than that nothing is set.</summary>
    private static IReadOnlyDictionary<string, long>? NodeSettingsOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, long>();
        try { return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, long>>(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static JsonObject? SettingsSaid(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static JsonArray Devices(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonNode.Parse(json) as JsonArray ?? []; }
        catch (System.Text.Json.JsonException) { return []; }
    }
}
