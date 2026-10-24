using System.Text.Json.Nodes;
using CloudEventData;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// Windlet.Market and what Windlet.Synchroniser makes of its facts, as one fake behind the seams the API sends and reads through:
/// a command sent to the market's queue shows in the index at once (<see cref="IMarketStore"/>) and its fact on the account's
/// stream (<see cref="Feed"/>), told as the Synchroniser tells it, addressed to the node that must act. The market's clock is
/// the test's: <see cref="Place"/>, <see cref="End"/> and <see cref="Lose"/> are its decisions. <see cref="Applies"/> off: what is
/// sent waits and nothing shows; <see cref="Readable"/> off: every read fails. Every envelope is checked as the component's own.
/// </summary>
public sealed class FakeMarket : IMarketStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Order> _orders = new(StringComparer.Ordinal);
    private readonly List<Order> _ordersInOrder = [];
    private readonly Dictionary<string, NodeRecord> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _runs = new(StringComparer.Ordinal);
    private readonly List<CloudEventRequest> _sent = [];

    public FakeEventFeed Feed { get; } = new();

    public bool Applies { get; set; } = true;
    public bool Readable { get; set; } = true;

    public IReadOnlyList<CloudEventRequest> Sent { get { lock (_gate) return _sent.ToList(); } }

    /// <summary>The payloads sent to the market for one command, in order.</summary>
    public IReadOnlyList<JsonObject> SentOf(string schema) => Sent.Where(r => BestEnvelopeNormalizer.ParseDataSchema(r.DataSchema?.ToString()).Item1 == schema).Select(r => (JsonObject)r.Data!).ToList();

    public static string NodeIdOf(string tenant, string name) => new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes($"{tenant}/{name}"))).ToString();

    public Task Receive(CloudEventRequest request)
    {
        var (schema, version) = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(request.Source?.ToString(), Is.EqualTo("market"), "the component's source");
            Assert.That(version, Is.EqualTo("1.0"));
            Assert.That(MarketCommands.Takes(schema), Is.True, $"'{schema}' is not the market's");
            Assert.That(request.Time, Is.Not.EqualTo(default(DateTime)));
        });
        var data = (JsonObject)request.Data!;
        Assert.That(data.Select(p => p.Key), Is.SubsetOf(MarketCommands.Fields[schema!]), $"{schema} carries only what its schema declares");
        lock (_gate)
        {
            _sent.Add(request);
            if (Applies) Apply(schema!, data);
        }
        return Task.CompletedTask;
    }

    private void Apply(string schema, JsonObject data)
    {
        var now = DateTime.UtcNow;
        var tenant = Text(data, "TenantId")!;
        switch (schema)
        {
            case "run-job":
            {
                var id = Text(data, "CorrelationId")!;
                if (_orders.ContainsKey(id)) return;
                var order = new Order
                {
                    Id = id, AccountId = tenant, Size = Text(data, "Size")!, Image = Text(data, "Image")!, DeadlineSeconds = data["DeadlineSeconds"]?.GetValue<int>(),
                    PricePerSecond = data["PricePerSecond"]!.GetValue<double>(), Currency = Text(data, "Currency")!, QueuedAt = now
                };
                _orders[id] = order;
                _runs[id] = data;
                _ordersInOrder.Add(order);
                Feed.Tell(tenant, "JobQueued", new JsonObject { ["order"] = id, ["cloud"] = "windlet", ["size"] = order.Size, ["image"] = order.Image, ["receipt"] = Receipt(order) }, id, now);
                break;
            }
            case "stop-job":
            {
                if (!_orders.TryGetValue(Text(data, "CorrelationId")!, out var order) || order.AccountId != tenant || !order.IsLive) return;
                if (order.NodeId is null) EndOrder(order, OrderOutcomes.Stopped, "stopped by its client", now);
                else if (order.StoppingSince is null)
                {
                    order.StoppingSince = now;
                    TellNode(order, "JobStopping", new JsonObject { ["job"] = order.Job ?? order.Id, ["order"] = order.Id, ["peer"] = order.Node, ["reason"] = "stopped by its client" }, now);
                }
                break;
            }
            case "register-node":
            {
                var name = Text(data, "Name")!;
                var id = NodeIdOf(tenant, name);
                if (_nodes.TryGetValue(id, out var held)) { held.KeyHash = Text(data, "KeyHash"); held.KeyCreatedAt = now; }
                else _nodes[id] = new NodeRecord { Id = id, Name = name, AccountId = tenant, KeyHash = Text(data, "KeyHash"), KeyCreatedAt = now, RegisteredAt = now };
                break;
            }
            case "revoke-node-key":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var revoked)) revoked.KeyHash = null;
                break;
            case "report-readings":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var node))
                {
                    node.Driver = Text(data, "Driver") ?? node.Driver;
                    node.Devices = (JsonArray)data["Devices"]!.DeepClone();
                    node.ObservedAt = now;
                    if (node.State != NodeStates.Up) SetState(node, NodeStates.Up, now);
                }
                break;
            case "report-facts":
                foreach (var fact in data["Facts"]!.AsArray().OfType<JsonObject>()) Record(fact, now);
                break;
        }
    }

    /// <summary>A node's fact on its order, once per id while the order is live, re-told under the order's correlation.</summary>
    private readonly HashSet<string> _factIds = new(StringComparer.Ordinal);
    private void Record(JsonObject fact, DateTime now)
    {
        var d = fact["data"] as JsonObject;
        var orderId = (d is null ? null : BestEvents.Text(d, "order") ?? BestEvents.Text(d, "job")) ?? BestEvents.Text(fact, "correlationid");
        if (orderId is null || !_orders.TryGetValue(orderId, out var order) || !order.IsLive || !_factIds.Add(BestEvents.Text(fact, "id")!)) return;
        switch (BestEvents.Text(fact, "type"))
        {
            case "ImagePulling" when order.Phase == OrderPhases.Queued: order.Phase = OrderPhases.Pulling; break;
            case "JobStarted": order.Phase = OrderPhases.Running; order.StartedAt ??= now; order.Job = d is null ? order.Id : BestEvents.Text(d, "job") ?? order.Id; break;
            case "JobFinished": Close(order, OrderOutcomes.Finished, null, now); break;
            case "JobFailed": Close(order, OrderOutcomes.Failed, d is null ? null : BestEvents.Text(d, "reason"), now); break;
            case "JobStopped": Close(order, OrderOutcomes.Stopped, d is null ? null : BestEvents.Text(d, "reason") ?? "stopped by its client", now); break;
        }
        var same = order.NodeTenantId == order.AccountId;
        if (!same)
        {
            // As the Synchroniser re-tells it: another account's node is opaque to the orderer.
            fact = (JsonObject)fact.DeepClone();
            fact["source"] = "best-peer";
            if (fact["data"] is JsonObject told) Opaque(told);
        }
        Feed.Retell(order.AccountId, fact, order.Id, same ? order.NodeId : null);
    }

    // ── the market's clock, as the test drives it ──

    /// <summary>Places the order on a node, as the clock would, and tells JobPlaced to the node.</summary>
    public void Place(string orderId, string nodeTenant, string nodeName, string device = "gpu-0")
    {
        lock (_gate)
        {
            var order = _orders[orderId];
            var node = _nodes[NodeIdOf(nodeTenant, nodeName)];
            order.Node = node.Name; order.NodeId = node.Id; order.NodeTenantId = nodeTenant; order.Device = device; order.PlacedAt = DateTime.UtcNow;
            TellNode(order, "JobPlaced", new JsonObject
            {
                ["job"] = order.Id, ["order"] = order.Id, ["peer"] = node.Name, ["device"] = device, ["image"] = order.Image, ["args"] = _runs[orderId]["Args"]?.DeepClone(),
                ["memory_bytes"] = _runs[orderId]["MemoryBytes"]?.DeepClone(), ["size"] = order.Size, ["deadline_seconds"] = order.DeadlineSeconds, ["receipt"] = Receipt(order)
            }, DateTime.UtcNow);
        }
    }

    /// <summary>The market ends the order (no node in time, its node lost, a stop never confirmed), and its node hears it.</summary>
    public void End(string orderId, string outcome, string reason)
    {
        lock (_gate) EndOrder(_orders[orderId], outcome, reason, DateTime.UtcNow);
    }

    /// <summary>A node silent past the market's bound.</summary>
    public void Lose(string tenant, string name)
    {
        lock (_gate) SetState(_nodes[NodeIdOf(tenant, name)], NodeStates.Lost, DateTime.UtcNow);
    }

    public Order? Order(string id) { lock (_gate) return _orders.GetValueOrDefault(id); }
    public NodeRecord? Node(string tenant, string name) { lock (_gate) return _nodes.GetValueOrDefault(NodeIdOf(tenant, name)); }

    private void EndOrder(Order order, string outcome, string reason, DateTime now)
    {
        if (!order.IsLive) return;
        Close(order, outcome, reason, now);
        TellNode(order, outcome == OrderOutcomes.Stopped ? "JobStopped" : "JobFailed", new JsonObject { ["job"] = order.Job ?? order.Id, ["order"] = order.Id, ["peer"] = order.Node, ["reason"] = reason }, now);
    }

    private static void Close(Order order, string outcome, string? reason, DateTime now)
    {
        order.Phase = OrderPhases.Ended; order.Outcome = outcome; order.Reason = reason; order.EndedAt = now;
    }

    private void SetState(NodeRecord node, string state, DateTime now)
    {
        node.State = state;
        Feed.Tell(node.AccountId, "NodeStateChanged", new JsonObject { ["node"] = node.Name, ["state"] = state }, node.Id, now);
    }

    /// <summary>As the Synchroniser tells it: on the ordering account, addressed to the node when it is that account's own, else a copy on the node's account kept to it.</summary>
    private void TellNode(Order order, string type, JsonObject data, DateTime now)
    {
        var same = order.NodeId is not null && order.NodeTenantId == order.AccountId;
        if (order.NodeId is not null && !same)
            Feed.Tell(order.NodeTenantId!, type, (JsonObject)data.DeepClone(), order.Id, now, node: order.NodeId, nodeOnly: true);
        if (order.NodeId is not null && !same) Opaque(data);
        Feed.Tell(order.AccountId, type, data, order.Id, now, node: same ? order.NodeId : null);
    }

    /// <summary>The orderer's copy of a fact about another account's node: neither the node's name nor its device.</summary>
    private static void Opaque(JsonObject told)
    {
        told.Remove("peer");
        told.Remove("device");
    }

    private static JsonObject Receipt(Order o) => new() { ["size"] = o.Size, ["price_per_second"] = o.PricePerSecond, ["currency"] = o.Currency };

    // ── the index ──

    private Task<(bool, T)> Read<T>(Func<T> read, T failed)
    {
        if (!Readable) return Task.FromResult((false, failed));
        lock (_gate) return Task.FromResult((true, read()));
    }

    public Task<(bool Success, Order? Order)> TryGetOrderAsync(string orderId) => Read(() => Copy(_orders.GetValueOrDefault(orderId)), null);

    public Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersAsync(string tenantId, string? phase, bool liveOnly, int limit) =>
        Read<IReadOnlyList<Order>>(() => _ordersInOrder.Where(o => o.AccountId == tenantId && (phase is null || o.Phase == phase) && (!liveOnly || o.IsLive))
            .Reverse().Take(limit).Select(o => Copy(o)!).ToList(), []);

    public Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersOnNodeAsync(string nodeId, int limit) =>
        Read<IReadOnlyList<Order>>(() => _ordersInOrder.Where(o => o.NodeId == nodeId).Reverse().Take(limit).Select(o => Copy(o)!).ToList(), []);

    public Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetLivePlacedOrdersAsync() =>
        Read<IReadOnlyList<Order>>(() => _ordersInOrder.Where(o => o.NodeId is not null && o.IsLive).Select(o => Copy(o)!).ToList(), []);

    public Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetNodesAsync(string tenantId) =>
        Read<IReadOnlyList<NodeRecord>>(() => _nodes.Values.Where(n => n.AccountId == tenantId).Select(n => Copy(n)!).ToList(), []);

    public Task<(bool Success, NodeRecord? Node)> TryGetNodeAsync(string tenantId, string name) => Read(() => Copy(_nodes.GetValueOrDefault(NodeIdOf(tenantId, name))), null);

    public Task<(bool Success, NodeRecord? Node)> TryFindNodeByKeyHashAsync(string keyHash) => Read(() => Copy(_nodes.Values.FirstOrDefault(n => n.KeyHash == keyHash)), null);

    public Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetKeyedNodesAsync() =>
        Read<IReadOnlyList<NodeRecord>>(() => _nodes.Values.Where(n => n.KeyHash is not null).Select(n => Copy(n)!).ToList(), []);

    private static Order? Copy(Order? o) => o is null ? null : new Order
    {
        Id = o.Id, AccountId = o.AccountId, Size = o.Size, Image = o.Image, DeadlineSeconds = o.DeadlineSeconds, PricePerSecond = o.PricePerSecond, Currency = o.Currency,
        Phase = o.Phase, Attempt = o.Attempt, QueuedAt = o.QueuedAt, PlacedAt = o.PlacedAt, StartedAt = o.StartedAt, EndedAt = o.EndedAt, Outcome = o.Outcome,
        Reason = o.Reason, Job = o.Job, Node = o.Node, NodeId = o.NodeId, NodeTenantId = o.NodeTenantId, Device = o.Device, StoppingSince = o.StoppingSince
    };

    private static NodeRecord? Copy(NodeRecord? n) => n is null ? null : new NodeRecord
    {
        Id = n.Id, Name = n.Name, AccountId = n.AccountId, KeyHash = n.KeyHash, KeyCreatedAt = n.KeyCreatedAt, RegisteredAt = n.RegisteredAt, State = n.State,
        Driver = n.Driver, ObservedAt = n.ObservedAt, Devices = (JsonArray)n.Devices.DeepClone()
    };

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}

/// <summary>The components' queues: Accounting's to its fake, the market's to its own.</summary>
public sealed class FakeQueues(FakeAccounting accounting, FakeMarket market) : ICommandBus
{
    public Task SendAsync(CloudEventRequest request, string queue) => queue switch
    {
        "sbq-windlet-accounting" => accounting.SendAsync(request),
        "sbq-windlet-market" => market.Receive(request),
        _ => throw new AssertionException($"no component takes the queue '{queue}'")
    };
}
