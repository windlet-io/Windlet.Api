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
/// stream (<see cref="Feed"/>), told as the Synchroniser tells it, addressed to the node that must act. The market's process
/// manager is the test's: its commands are applied as the market applies them, and <see cref="Place"/>, <see cref="End"/>,
/// <see cref="Up"/> and <see cref="Lose"/> are its decisions taken directly. A node's readings land as Windlet.Telemetry keeps
/// them (<see cref="IReadingsBus"/>): its latest, with no change of state. <see cref="Applies"/> off: what is sent waits and
/// nothing shows; <see cref="Readable"/> off: every read fails. Every envelope is checked as the component's own.
/// </summary>
public sealed class FakeMarket : IMarketStore, IReadingsBus, IReadingsFeed
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Order> _orders = new(StringComparer.Ordinal);
    private readonly List<Order> _ordersInOrder = [];
    private readonly HashSet<(string Order, string Name)> _landed = [];
    private readonly Dictionary<string, NodeRecord> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _runs = new(StringComparer.Ordinal);
    private readonly List<CloudEventRequest> _sent = [];

    public FakeEventFeed Feed { get; } = new();

    public bool Applies { get; set; } = true;
    public bool Readable { get; set; } = true;
    /// <summary>The telemetry's pulse get-market-board serves.</summary>
    public TelemetryPulse? Pulse { get; set; }
    private readonly List<NodeReadings> _published = [];
    public IReadOnlyList<NodeReadings> Published { get { lock (_gate) return _published.ToList(); } }
    private readonly List<DateTime> _pulses = [];
    private readonly List<System.Threading.Channels.Channel<NodeReadings>> _readers = [];

    /// <summary>The readings exchange read back: every reading published from the read on, as each host reads it.</summary>
    public bool IsOn { get; set; } = true;

    public Task<IReadingsSubscription> OpenAsync(CancellationToken ct)
    {
        var channel = System.Threading.Channels.Channel.CreateUnbounded<NodeReadings>();
        lock (_gate) _readers.Add(channel);
        return Task.FromResult<IReadingsSubscription>(new ReadingsRead(this, channel));
    }

    private sealed class ReadingsRead(FakeMarket market, System.Threading.Channels.Channel<NodeReadings> channel) : IReadingsSubscription
    {
        public System.Threading.Channels.ChannelReader<NodeReadings> Readings => channel.Reader;

        public ValueTask DisposeAsync()
        {
            lock (market._gate) market._readers.Remove(channel);
            channel.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
    /// <summary>The edge's pulses, as the readings exchange got them.</summary>
    public IReadOnlyList<DateTime> Pulses { get { lock (_gate) return _pulses.ToList(); } }

    public Task PublishPulseAsync(DateTime at)
    {
        lock (_gate) _pulses.Add(at);
        return Task.CompletedTask;
    }

    /// <summary>How long a reading takes to show in a read, as the telemetry index shows a write only after its refresh: none by default.</summary>
    public TimeSpan IndexLag { get; set; } = TimeSpan.Zero;
    /// <summary>The fold has not reached what a node just landed: land-job-result changes nothing yet.</summary>
    public bool LandingsBehind { get; set; }

    /// <summary>A node's readings as the telemetry keeps them: its latest driver and devices, and when the edge took them.</summary>
    public Task PublishAsync(NodeReadings readings)
    {
        lock (_gate)
        {
            _published.Add(readings);
            foreach (var reader in _readers) reader.Writer.TryWrite(readings);
        }
        if (IndexLag > TimeSpan.Zero) _ = Task.Delay(IndexLag).ContinueWith(_ => Keep(readings), TaskScheduler.Default);
        else Keep(readings);
        return Task.CompletedTask;
    }

    private void Keep(NodeReadings readings)
    {
        lock (_gate)
        {
            if (_nodes.TryGetValue(readings.NodeId, out var node))
            {
                node.Driver = readings.Driver;
                node.Devices = (JsonArray)readings.Devices.DeepClone();
                node.ObservedAt = readings.ReceivedAt;
                node.HostMemoryBytes = readings.HostMemoryBytes;
                node.Build = readings.Build;
                node.DownloadBytesPerSecond = readings.DownloadBytesPerSecond;
                node.DownloadMeasuredAt = readings.DownloadMeasuredAt;
                node.LinkMbps = readings.LinkMbps;
                node.FreeDiskBytes = readings.FreeDiskBytes;
                node.ImageBoundBytes = readings.ImageBoundBytes;
                node.SettingsSaid = readings.Settings?.DeepClone() as JsonObject;
                node.ImageRoomBytes = readings.ImageRoomBytes;
                node.Draining = readings.Draining;
                node.JobNetwork = readings.JobNetwork;
                node.JobPort = readings.JobPort;
                node.JobLand = readings.JobLand;
                node.Contract = readings.Contract;
                node.FailedBuild = readings.FailedBuild;
            }
        }
    }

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
        Assert.That(data.Select(p => p.Key), Is.SubsetOf(MarketCommands.Fields[schema!].Append(CommandSender.IdField).Append(CommandSender.KindField).Append(CommandSender.KeyField).Append(CommandSender.KeyLabelField)), $"{schema} carries only what its schema declares, and its sender");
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
                    Id = id, AccountId = tenant, Size = Text(data, "Size") ?? string.Empty, Asked = Text(data, "Asked"),
                    Accepted = (data["Accepted"] as JsonArray ?? []).OfType<JsonObject>().Select(a => new AcceptedOffer(Text(a, "Offer")!, a["PricePerSecond"]!.GetValue<double>(), Text(a, "Model"),
                        (a["DeviceNames"] as JsonArray ?? []).Select(n => n!.GetValue<string>()).ToList())).ToList(), Image = Text(data, "Image")!, Args = (data["Args"] as JsonArray ?? []).Select(a => a!.GetValue<string>()).ToList(), DeadlineSeconds = data["DeadlineSeconds"]?.GetValue<int>(),
                    PricePerSecond = data["PricePerSecond"]!.GetValue<double>(), Currency = Text(data, "Currency")!, QueuedAt = now,
                    OrderedBy = Text(data, CommandSender.IdField), OrderedByKind = Text(data, CommandSender.KindField),
                    OrderedByKey = Text(data, CommandSender.KeyField), OrderedByKeyLabel = Text(data, CommandSender.KeyLabelField),
                    MemoryBytes = data["MemoryBytes"]!.GetValue<long>(), ComputeApi = Text(data, "ComputeApi")!, ComputeVersion = Text(data, "ComputeVersion"),
                    HostMemoryBytes = data["HostMemoryBytes"]?.GetValue<long>(), DiskBytes = data["DiskBytes"]?.GetValue<long>(), ImageBytes = data["ImageBytes"]?.GetValue<long>(),
                    Network = Text(data, "Network"), Land = data["Land"] is JsonValue land && land.GetValue<bool>(), Sites = (data["Sites"] as JsonArray ?? []).Select(n => n!.GetValue<string>()).ToList(),
                    Port = data["Port"]?.GetValue<int>(), Endpoint = Text(data, "Endpoint"), Name = Text(data, "Name")?.Trim() is { Length: > 0 } name ? name : null, KeepDays = data["DiskBytes"] is null ? null : data["KeepDays"]?.GetValue<int>(),
                    Inputs = (data["Inputs"] as JsonArray ?? []).Select(n => n!.GetValue<string>()).ToList(),
                    ResolvedInputs = (data["ResolvedInputs"] as JsonArray ?? []).OfType<JsonObject>().Select(i => new InputObject(Text(i, "Key")!, i["Bytes"]!.GetValue<long>(), Text(i, "Store"))).ToList(),
                    HeldToNode = Text(data, "Node")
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
                if (_nodes.TryGetValue(id, out var held)) { held.KeyHash = Text(data, "KeyHash"); held.KeyCreatedAt = now; held.KeyRevokedAt = null; }
                else _nodes[id] = new NodeRecord { Id = id, Name = name, AccountId = tenant, KeyHash = Text(data, "KeyHash"), KeyLabel = name, KeyCreatedAt = now, RegisteredAt = now };
                break;
            }
            case "set-node-setting":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var configured))
                {
                    var settings = new Dictionary<string, long>(configured.Settings ?? new Dictionary<string, long>());
                    if (data["Value"] is JsonValue chosen && chosen.TryGetValue<long>(out var value)) settings[Text(data, "Name")!] = value;
                    else settings.Remove(Text(data, "Name")!);
                    configured.Settings = settings;
                }
                break;
            case "revoke-node-key":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var revoked)) { revoked.KeyHash = null; revoked.KeyRevokedAt = now; }
                break;
            case "place-job":
                if (_orders.TryGetValue(Text(data, "CorrelationId")!, out var toPlace) && toPlace.AccountId == tenant && toPlace.IsLive && toPlace.NodeId is null
                    && _nodes.ContainsKey(Text(data, "NodeId")!))
                {
                    var asOffer = Text(data, "Offer");
                    if (toPlace.Asked is null ? asOffer is not null : toPlace.Accepted.All(a => a.Offer != asOffer)) break;
                    if (toPlace.Accepted.FirstOrDefault(a => a.Offer == asOffer) is { } sold) (toPlace.Offer, toPlace.Model, toPlace.PricePerSecond) = (sold.Offer, sold.Model, sold.PricePerSecond);
                    PlaceOrder(toPlace, _nodes[Text(data, "NodeId")!], Text(data, "Device")!);
                }
                break;
            case "fail-job":
                if (_orders.TryGetValue(Text(data, "CorrelationId")!, out var toFail) && toFail.AccountId == tenant)
                {
                    if (Text(data, "Why") == "node-lost" && toFail.NodeId is not null) EndOrder(toFail, OrderOutcomes.Lost, "the node that ran it was lost", now);
                    if (Text(data, "Why") == "inputs-not-fetched" && toFail.NodeId is not null && toFail.StartedAt is null) EndOrder(toFail, OrderOutcomes.Failed, "its inputs were not fetched within storage.input_seconds", now);
                    if (Text(data, "Why") == "no-node-in-time" && toFail.NodeId is null) EndOrder(toFail, OrderOutcomes.Failed, "no node could take it within the platform's queue wait", now);
                }
                break;
            case "stop-overdue-job":
                if (_orders.TryGetValue(Text(data, "CorrelationId")!, out var overdue) && overdue.AccountId == tenant && overdue.IsLive && overdue.NodeId is not null && overdue.StoppingSince is null)
                {
                    overdue.StoppingSince = now;
                    TellNode(overdue, "JobStopping", new JsonObject { ["job"] = overdue.Job ?? overdue.Id, ["order"] = overdue.Id, ["peer"] = overdue.Node, ["reason"] = "past its deadline_seconds" }, now);
                }
                break;
            case "end-unconfirmed-stop":
                if (_orders.TryGetValue(Text(data, "CorrelationId")!, out var unconfirmed) && unconfirmed.AccountId == tenant && unconfirmed.StoppingSince is not null)
                    EndOrder(unconfirmed, OrderOutcomes.Stopped, "the node did not confirm in time", now);
                break;
            case "mark-node-up":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var heard) && heard.KeyHash is not null && heard.State != NodeStates.Up) SetState(heard, NodeStates.Up, now);
                break;
            case "mark-node-lost":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var silent) && silent.State == NodeStates.Up) SetState(silent, NodeStates.Lost, now);
                break;
            case "mark-node-idle":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var free) && free.KeyHash is not null && free.State == NodeStates.Up && free.OnMarket && free.IdleSince is null)
                {
                    free.IdleSince = data["Since"]!.GetValue<DateTime>().ToUniversalTime();
                    Feed.Tell(free.AccountId, "NodeChanged", new JsonObject { ["node"] = free.Name, ["event"] = "NodeIdled" }, free.Id, now);
                }
                break;
            case "mark-node-active":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var taken) && taken.IdleSince is not null)
                {
                    taken.IdleSince = null;
                    Feed.Tell(taken.AccountId, "NodeChanged", new JsonObject { ["node"] = taken.Name, ["event"] = "NodeIdleEnded" }, taken.Id, now);
                }
                break;
            case "store-job-output":
                if (_orders.TryGetValue(Text(data, "CorrelationId")!, out var toStore) && toStore.AccountId == tenant && toStore.OutputState == OutputStates.Pending)
                {
                    var files = (data["Files"] as JsonArray ?? []).OfType<JsonObject>().Select(f => new OutputFile(Text(f, "Path")!, f["Bytes"]!.GetValue<long>(), f["Offset"]?.GetValue<long>())).ToList();
                    toStore.OutputArchive = Text(data, "Archive");
                    toStore.OutputStore = Text(data, "Store");
                    toStore.OutputSha256 = Text(data, "Sha256");
                    toStore.OutputState = OutputStates.Stored; toStore.OutputAt = now; toStore.OutputBytes = data["Bytes"]!.GetValue<long>(); toStore.OutputFileCount = files.Count;
                    toStore.OutputFiles = files; toStore.OutputFilesTruncated = data["FilesTruncated"]!.GetValue<bool>(); toStore.OutputSeconds = data["Seconds"]!.GetValue<int>();
                    Feed.Tell(tenant, "OutputsStored", new JsonObject { ["order"] = toStore.Id, ["bytes"] = toStore.OutputBytes, ["files"] = new JsonArray(files.Take(100).Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["bytes"] = f.Bytes }).ToArray()),
                        ["files_truncated"] = toStore.OutputFilesTruncated, ["seconds"] = toStore.OutputSeconds }, toStore.Id, now);
                }
                break;
            case "land-job-result":
                if (!LandingsBehind && _orders.TryGetValue(Text(data, "CorrelationId")!, out var landing) && landing.AccountId == tenant && landing.Land && _landed.Add((landing.Id, Text(data, "Name")!)))
                {
                    landing.LandedCount++; landing.LandedBytes += data["Bytes"]!.GetValue<long>();
                    var landedIn = Text(data, "Store");
                    if (landedIn is not null) landing.LandedStore = landedIn;
                    Feed.Tell(tenant, "ResultLanded", new JsonObject { ["order"] = landing.Id, ["name"] = Text(data, "Name"), ["bytes"] = data["Bytes"]!.GetValue<long>(), ["sha256"] = Text(data, "Sha256"), ["key"] = landedIn is null ? $"landed/{landing.Id}/{Text(data, "Name")}" : null, ["store"] = landedIn }, landing.Id, now);
                }
                break;
            case "fail-job-output":
                if (_orders.TryGetValue(Text(data, "CorrelationId")!, out var outputFailed) && outputFailed.AccountId == tenant && outputFailed.OutputState == OutputStates.Pending)
                {
                    outputFailed.OutputState = OutputStates.Failed; outputFailed.OutputReason = Text(data, "Reason");
                    Feed.Tell(tenant, "OutputFailed", new JsonObject { ["order"] = outputFailed.Id, ["reason"] = outputFailed.OutputReason }, outputFailed.Id, now);
                }
                break;
            case "forget-job-output":
                if (_orders.TryGetValue(Text(data, "CorrelationId")!, out var forgotten) && forgotten.AccountId == tenant && forgotten.OutputState == OutputStates.Stored)
                {
                    forgotten.OutputState = OutputStates.Forgotten;
                    Feed.Tell(tenant, "OutputForgotten", new JsonObject { ["order"] = forgotten.Id }, forgotten.Id, now);
                }
                break;
            case "set-job-output-keep":
                if (_orders.TryGetValue(Text(data, "CorrelationId")!, out var keeping) && keeping.AccountId == tenant && keeping.DiskBytes is not null && keeping.OutputState is not (OutputStates.Failed or OutputStates.Forgotten))
                {
                    keeping.KeepDays = data["Days"]?.GetValue<int>();
                    keeping.KeepUntil = Text(data, "Until") is { } until ? DateTime.Parse(until, null, System.Globalization.DateTimeStyles.AdjustToUniversal) : null;
                    Feed.Tell(tenant, "OrderChanged", new JsonObject { ["order"] = keeping.Id, ["event"] = "OutputKeepSet" }, keeping.Id, now);
                }
                break;
            case "set-job-output-name":
                if (_orders.TryGetValue(Text(data, "CorrelationId")!, out var naming) && naming.AccountId == tenant && naming.OutputState == OutputStates.Stored)
                {
                    var path = Text(data, "Path")!;
                    var others = naming.OutputNames.Where(n => n.Path != path);
                    naming.OutputNames = (Text(data, "Name") is { } name ? others.Append(new OutputName(path, name)) : others).OrderBy(n => n.Path, StringComparer.Ordinal).ToList();
                    Feed.Tell(tenant, "OrderChanged", new JsonObject { ["order"] = naming.Id, ["event"] = "OutputFileNamed" }, naming.Id, now);
                }
                break;
            case "record-order-results":
                if (_orders.TryGetValue(Text(data, "CorrelationId")!, out var resulted) && resulted.AccountId == tenant && resulted.Phase == OrderPhases.Ended
                    && data["Bytes"]!.GetValue<long>() is var resultsBytes && (resultsBytes > 0 || resulted.ResultsBytes is not null))
                {
                    resulted.ResultsBytes = resultsBytes > 0 ? resultsBytes : null;
                    resulted.ResultsSetAt = resultsBytes > 0 ? now : null;
                    Feed.Tell(tenant, "OrderChanged", new JsonObject { ["order"] = resulted.Id, ["event"] = "OrderResultsSet" }, resulted.Id, now);
                }
                break;
            case "expire-job-output":
                if (_orders.TryGetValue(Text(data, "CorrelationId")!, out var expired) && expired.AccountId == tenant && expired.OutputState == OutputStates.Stored)
                {
                    expired.OutputState = OutputStates.Forgotten; expired.OutputReason = Text(data, "Reason"); expired.OutputAt = now;
                    Feed.Tell(tenant, "OutputExpired", new JsonObject { ["order"] = expired.Id, ["reason"] = expired.OutputReason }, expired.Id, now);
                }
                break;
            case "report-facts":
                foreach (var fact in data["Facts"]!.AsArray().OfType<JsonObject>()) Record(fact, now);
                break;
            case "onboard-node":
            {
                var name = Text(data, "Name")!;
                var id = NodeIdOf(tenant, name);
                var expires = DateTime.Parse(Text(data, "ExpiresAt")!, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
                var broughtOnBy = Text(data, CommandSender.KindField) is CommandSender.Person or CommandSender.Agent ? Text(data, CommandSender.IdField) : null;
                if (!_nodes.TryGetValue(id, out var onboarding))
                    _nodes[id] = new NodeRecord { Id = id, Name = name, AccountId = tenant, RegisteredAt = now, Status = NodeStatuses.Onboarding, TokenHash = Text(data, "TokenHash"), ExpiresAt = expires, BroughtOnBy = broughtOnBy };
                else if (onboarding.Status == NodeStatuses.Onboarding) { onboarding.TokenHash = Text(data, "TokenHash"); onboarding.ExpiresAt = expires; onboarding.BroughtOnBy ??= broughtOnBy; }
                break;
            }
            case "claim-onboarding":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var claimed) && claimed.Status == NodeStatuses.Onboarding
                    && claimed.TokenHash == Text(data, "TokenHash") && claimed.ExpiresAt > now)
                {
                    claimed.Status = NodeStatuses.Onboarded; claimed.TokenHash = null; claimed.ExpiresAt = null; claimed.OnboardedAt = now;
                    claimed.KeyHash = Text(data, "KeyHash"); claimed.KeyLabel = claimed.Name; claimed.KeyCreatedAt = now; claimed.KeyRevokedAt = null;
                    if (data["Opens"] is JsonValue opens && opens.TryGetValue<bool>(out var open) && open) claimed.Status = NodeStatuses.Open;
                }
                break;
            case "open-node":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var opened) && opened.Status is NodeStatuses.Onboarded or NodeStatuses.Closed && opened.KeyHash is not null)
                    opened.Status = NodeStatuses.Open;
                break;
            case "close-node":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var closed) && closed.OnMarket) { closed.Status = NodeStatuses.Closed; closed.IdleSince = null; }
                break;
            case "retire-node":
                if (_nodes.TryGetValue(NodeIdOf(tenant, Text(data, "Node")!), out var retired) && retired.Status != NodeStatuses.Retired)
                {
                    if (retired.KeyHash is not null) retired.KeyRevokedAt = now;
                    retired.Status = NodeStatuses.Retired; retired.RetiredAt = now; retired.KeyHash = null; retired.TokenHash = null; retired.IdleSince = null;
                }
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
            case "InputsFetched" when order.StartedAt is not null: return;
            case "ImagePulling" when order.Phase == OrderPhases.Queued: order.Phase = OrderPhases.Pulling; break;
            case "JobStarted": order.Phase = OrderPhases.Running; order.StartedAt ??= now; order.Job = d is null ? order.Id : BestEvents.Text(d, "job") ?? order.Id; break;
            case "JobListening" when order.Port is not null && order.StartedAt is not null: order.ListeningAt ??= now; break;
            case "JobFinished": Close(order, OrderOutcomes.Finished, null, now); order.ExitCode = d?["exit_code"]?.GetValue<int>(); break;
            case "JobFailed": Close(order, OrderOutcomes.Failed, d is null ? null : BestEvents.Text(d, "reason"), now, d?["output_follows"]?.GetValue<bool>() == true); break;
            case "JobStopped": Close(order, OrderOutcomes.Stopped, d is null ? null : BestEvents.Text(d, "reason") ?? "stopped by its client", now); break;
        }
        var same = order.NodeTenantId == order.AccountId;
        if (!same)
        {
            // As the Synchroniser re-tells it: another account's node is opaque to the orderer.
            fact = (JsonObject)fact.DeepClone();
            fact["source"] = "windlet-node";
            if (fact["data"] is JsonObject told) Opaque(told);
        }
        Feed.Retell(order.AccountId, fact, order.Id, same ? order.NodeId : null);
    }

    // ── the market's process manager, as the test drives it ──

    /// <summary>Places the order on a node, as the process manager would, and tells JobPlaced to the node; an order by an offer or a filter as one of its offers, at that offer's price.</summary>
    public void Place(string orderId, string nodeTenant, string nodeName, string device = "gpu-0", string? offer = null)
    {
        lock (_gate)
        {
            var order = _orders[orderId];
            if (offer is not null && order.Accepted.Single(a => a.Offer == offer) is var sold)
                (order.Offer, order.Model, order.PricePerSecond) = (sold.Offer, sold.Model, sold.PricePerSecond);
            PlaceOrder(order, _nodes[NodeIdOf(nodeTenant, nodeName)], device);
        }
    }

    private void PlaceOrder(Order order, NodeRecord node, string device)
    {
        order.Node = node.Name; order.NodeId = node.Id; order.NodeTenantId = node.AccountId; order.Device = device; order.PlacedAt = DateTime.UtcNow;
        TellNode(order, "JobPlaced", new JsonObject
        {
            ["job"] = order.Id, ["order"] = order.Id, ["peer"] = node.Name, ["device"] = device, ["image"] = order.Image, ["args"] = _runs[order.Id]["Args"]?.DeepClone(),
            ["memory_bytes"] = _runs[order.Id]["MemoryBytes"]?.DeepClone(), ["size"] = order.Size, ["deadline_seconds"] = order.DeadlineSeconds, ["receipt"] = Receipt(order),
            ["disk_bytes"] = order.DiskBytes
        }, DateTime.UtcNow);
    }

    /// <summary>Orders that ran on a node and ended, newer than every order before them, as an index holds a busy node's past.</summary>
    public void HoldEndedOn(string nodeTenant, string nodeName, int count)
    {
        lock (_gate)
        {
            var node = _nodes[NodeIdOf(nodeTenant, nodeName)];
            for (var i = 0; i < count; i++)
            {
                var order = new Order
                {
                    Id = Guid.NewGuid().ToString(), AccountId = Guid.NewGuid().ToString(), Size = "small", Image = "ghcr.io/example/x:1", Currency = "EUR",
                    Phase = OrderPhases.Ended, QueuedAt = DateTime.UtcNow, Node = node.Name, NodeId = node.Id, NodeTenantId = node.AccountId, Device = "gpu-0"
                };
                _orders[order.Id] = order;
                _ordersInOrder.Add(order);
            }
        }
    }

    /// <summary>Its job started, as far as the reads go.</summary>
    public void Start(string orderId) { lock (_gate) { _orders[orderId].Phase = OrderPhases.Running; _orders[orderId].StartedAt ??= DateTime.UtcNow.AddSeconds(-5); } }

    /// <summary>Its node failed the order before its job started: queued again as its next attempt, off the node, as the market does.</summary>
    public void Requeue(string orderId, string reason)
    {
        lock (_gate)
        {
            var order = _orders[orderId];
            var now = DateTime.UtcNow;
            order.Attempts = [.. order.Attempts, new OrderAttempt(order.Attempt, reason, now, order.NodeId)];
            order.Attempt++; order.RequeuedAt = now; order.Phase = OrderPhases.Queued;
            order.Node = null; order.NodeId = null; order.NodeTenantId = null; order.Device = null; order.PlacedAt = null;
            Feed.Tell(order.AccountId, "JobQueued", new JsonObject { ["order"] = order.Id, ["attempt"] = order.Attempt, ["reason"] = reason, ["receipt"] = Receipt(order) }, order.Id, now);
        }
    }

    /// <summary>A node heard: up, as the process manager finds it.</summary>
    public void Up(string tenant, string name)
    {
        lock (_gate) SetState(_nodes[NodeIdOf(tenant, name)], NodeStates.Up, DateTime.UtcNow);
    }

    /// <summary>The market ends the order (no node in time, its node lost, a stop never confirmed), and its node hears it.</summary>
    public void End(string orderId, string outcome, string reason)
    {
        lock (_gate) EndOrder(_orders[orderId], outcome, reason, DateTime.UtcNow);
    }

    public void Fail(string orderId, string reason)
    {
        lock (_gate) { var o = _orders[orderId]; o.OutputState = OutputStates.Failed; o.OutputReason = reason; }
    }

    /// <summary>A node silent past the market's bound.</summary>
    public void Lose(string tenant, string name)
    {
        lock (_gate) SetState(_nodes[NodeIdOf(tenant, name)], NodeStates.Lost, DateTime.UtcNow);
    }

    public Order? Order(string id) { lock (_gate) return _orders.GetValueOrDefault(id); }
    public IReadOnlyList<Order> AllOrders() { lock (_gate) return _orders.Values.ToList(); }
    public void Seed(Order order) { lock (_gate) { _orders[order.Id] = order; _ordersInOrder.Add(order); } }
    public NodeRecord? Node(string tenant, string name) { lock (_gate) return _nodes.GetValueOrDefault(NodeIdOf(tenant, name)); }

    private void EndOrder(Order order, string outcome, string reason, DateTime now)
    {
        if (!order.IsLive) return;
        Close(order, outcome, reason, now);
        TellNode(order, outcome == OrderOutcomes.Stopped ? "JobStopped" : "JobFailed", new JsonObject { ["job"] = order.Job ?? order.Id, ["order"] = order.Id, ["peer"] = order.Node, ["reason"] = reason }, now);
    }

    private static void Close(Order order, string outcome, string? reason, DateTime now, bool followsAFailure = false)
    {
        var wasLive = order.IsLive;
        order.Phase = OrderPhases.Ended; order.Outcome = outcome; order.Reason = reason; order.EndedAt = now;
        ExpectOutput(order, wasLive, followsAFailure);
    }

    private static void ExpectOutput(Order order, bool wasLive, bool followsAFailure)
    {
        if (wasLive && !order.IsLive && order.StartedAt is not null && (order.Outcome is OrderOutcomes.Finished or OrderOutcomes.Stopped || followsAFailure)) order.OutputState = OutputStates.Pending;
    }

    private void SetState(NodeRecord node, string state, DateTime now)
    {
        node.State = state;
        if (state != NodeStates.Up) node.IdleSince = null;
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

    private static JsonObject Receipt(Order o) => o.Asked is { } asked
        ? new() { ["asked"] = asked, ["accepted"] = new JsonArray([.. o.Accepted.Select(a => (JsonNode)new JsonObject { ["offer"] = a.Offer, ["model"] = a.Model, ["price_per_second"] = a.PricePerSecond })]), ["offer"] = o.Offer, ["model"] = o.Model, ["price_per_second"] = o.PricePerSecond, ["currency"] = o.Currency }
        : new() { ["size"] = o.Size, ["price_per_second"] = o.PricePerSecond, ["currency"] = o.Currency };

    // ── the index ──

    private Task<(bool, T)> Read<T>(Func<T> read, T failed)
    {
        if (!Readable) return Task.FromResult((false, failed));
        lock (_gate) return Task.FromResult((true, read()));
    }

    public Task<(bool Success, Order? Order)> TryGetOrderAsync(string orderId) => Read(() => Copy(_orders.GetValueOrDefault(orderId)), null);

    /// <summary>The accounts whose queued orders were read alone, as the streams' waits are: one entry a read.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> QueuedRead { get; } = new();

    public Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersAsync(string tenantId, string? phase, bool liveOnly, int limit)
    {
        if (phase == OrderPhases.Queued) QueuedRead.Enqueue(tenantId);
        return Read<IReadOnlyList<Order>>(() => _ordersInOrder.Where(o => o.AccountId == tenantId && (phase is null || o.Phase == phase) && (!liveOnly || o.IsLive))
            .Reverse().Take(limit).Select(o => Copy(o)!).ToList(), []);
    }

    public Task<(bool Success, long Live, long Queued)> TryCountLiveOrdersAsync(string tenantId)
    {
        lock (_gate)
            return Task.FromResult(Readable
                ? (true, _ordersInOrder.LongCount(o => o.AccountId == tenantId && o.IsLive), _ordersInOrder.LongCount(o => o.AccountId == tenantId && o.IsLive && o.Phase == OrderPhases.Queued))
                : (false, 0L, 0L));
    }

    public Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersRunOnNodeAsync(string nodeId, DateTime from, DateTime to, int limit) =>
        Read<IReadOnlyList<Order>>(() => _ordersInOrder.Where(o => o.NodeId == nodeId && o.StartedAt is { } s && s <= to && !(o.EndedAt is { } e && e < from))
            .OrderByDescending(o => o.StartedAt).Take(limit).Select(o => Copy(o)!).ToList(), []);

    public Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetOrdersOnNodeAsync(string nodeId, int limit) =>
        Read<IReadOnlyList<Order>>(() => _ordersInOrder.Where(o => o.NodeId == nodeId).Reverse().Take(limit).Select(o => Copy(o)!).ToList(), []);

    private int _refreshes;
    /// <summary>How many times the index was made searchable (RefreshAsync).</summary>
    public int Refreshes => Volatile.Read(ref _refreshes);

    private IReadOnlyList<Order>? _searchablePlaced;
    /// <summary>On: the placed orders are searched as the last <see cref="RefreshAsync"/> left them, as the Synchroniser's writes
    /// wait for no refresh. Off (the default): every write shows at once.</summary>
    public bool Unrefreshed
    {
        get { lock (_gate) return _searchablePlaced is not null; }
        set { lock (_gate) _searchablePlaced = value ? LivePlaced() : null; }
    }

    private List<Order> LivePlaced() => _ordersInOrder.Where(o => o.NodeId is not null && o.IsLive).Select(o => Copy(o)!).ToList();

    /// <summary>Off: a refresh fails, and what is searchable stays as it was.</summary>
    public bool Refreshable { get; set; } = true;

    public Task<bool> RefreshAsync()
    {
        Interlocked.Increment(ref _refreshes);
        if (!Readable || !Refreshable) return Task.FromResult(false);
        lock (_gate) if (_searchablePlaced is not null) _searchablePlaced = LivePlaced();
        return Task.FromResult(true);
    }

    public Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetPendingOutputOrdersAsync() =>
        Read<IReadOnlyList<Order>>(() => _ordersInOrder.Where(o => o.OutputState == OutputStates.Pending).Select(o => Copy(o)!).ToList(), []);

    public Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetUndrawnRunsAsync(int limit) =>
        Read<IReadOnlyList<Order>>(() => _ordersInOrder.Where(o => o.BilledMillionths > 0 && o.DrawnMillionths is null).OrderByDescending(o => o.EndedAt).Take(limit).Select(o => Copy(o)!).ToList(), []);

    public Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetLivePlacedOrdersAsync() =>
        Read<IReadOnlyList<Order>>(() => _searchablePlaced ?? LivePlaced(), []);

    public Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetNodesAsync(string tenantId, bool withReadings = false) =>
        Read<IReadOnlyList<NodeRecord>>(() => _nodes.Values.Where(n => n.AccountId == tenantId).Select(n => Copy(n, withReadings)!).ToList(), []);

    public Task<(bool Success, NodeRecord? Node)> TryGetNodeAsync(string tenantId, string name, bool withReadings = false) => Read(() => Copy(_nodes.GetValueOrDefault(NodeIdOf(tenantId, name)), withReadings), null);

    public Task<(bool Success, NodeRecord? Node)> TryGetNodeByIdAsync(string nodeId, bool withReadings = false) => Read(() => Copy(_nodes.GetValueOrDefault(nodeId), withReadings), null);

    public Task<(bool Success, NodeRecord? Node)> TryFindNodeByKeyHashAsync(string keyHash) => Read(() => Copy(_nodes.Values.FirstOrDefault(n => n.KeyHash == keyHash)), null);

    public Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetKeyedNodesAsync() =>
        Read<IReadOnlyList<NodeRecord>>(() => _nodes.Values.Where(n => n.KeyHash is not null).Select(n => Copy(n)!).ToList(), []);

    public Task<(bool Success, IReadOnlyList<Order> Orders)> TryGetLiveOrdersAsync() =>
        Read<IReadOnlyList<Order>>(() => _ordersInOrder.Where(o => o.IsLive).Select(o => Copy(o)!).ToList(), []);

    public Task<(bool Success, IReadOnlyList<NodeRecord> Nodes)> TryGetAllNodesAsync() =>
        Read<IReadOnlyList<NodeRecord>>(() => _nodes.Values.Select(n => Copy(n)!).ToList(), []);

    public Task<(bool Success, TelemetryPulse? Pulse)> TryGetTelemetryPulseAsync() => Read(() => Pulse, null);

    private static Order? Copy(Order? o) => o is null ? null : new Order
    {
        Id = o.Id, AccountId = o.AccountId, Size = o.Size, Asked = o.Asked, Accepted = o.Accepted, Offer = o.Offer, Model = o.Model, Image = o.Image, Name = o.Name, Args = o.Args, DeadlineSeconds = o.DeadlineSeconds, PricePerSecond = o.PricePerSecond, Currency = o.Currency,
        MemoryBytes = o.MemoryBytes, ComputeApi = o.ComputeApi, ComputeVersion = o.ComputeVersion, HostMemoryBytes = o.HostMemoryBytes,
        DiskBytes = o.DiskBytes, ImageBytes = o.ImageBytes, Network = o.Network, Land = o.Land, LandedCount = o.LandedCount, ExitCode = o.ExitCode, LandedBytes = o.LandedBytes, LandedStore = o.LandedStore, Sites = o.Sites, Port = o.Port, Endpoint = o.Endpoint, ListeningAt = o.ListeningAt, Inputs = o.Inputs, ResolvedInputs = o.ResolvedInputs, OutputState = o.OutputState, OutputBytes = o.OutputBytes, OutputFileCount = o.OutputFileCount, OutputArchive = o.OutputArchive, OutputStore = o.OutputStore, OutputSha256 = o.OutputSha256,
        OutputFiles = o.OutputFiles, OutputNames = o.OutputNames, OutputFilesTruncated = o.OutputFilesTruncated, OutputSeconds = o.OutputSeconds, OutputReason = o.OutputReason, OutputAt = o.OutputAt, KeepDays = o.KeepDays, KeepUntil = o.KeepUntil, ResultsBytes = o.ResultsBytes, ResultsSetAt = o.ResultsSetAt,
        OrderedBy = o.OrderedBy, OrderedByKind = o.OrderedByKind, OrderedByKey = o.OrderedByKey, OrderedByKeyLabel = o.OrderedByKeyLabel, Phase = o.Phase, Attempt = o.Attempt, Attempts = o.Attempts, RequeuedAt = o.RequeuedAt, QueuedAt = o.QueuedAt, PlacedAt = o.PlacedAt, StartedAt = o.StartedAt, EndedAt = o.EndedAt, MeteredSeconds = o.MeteredSeconds, BilledSeconds = o.BilledSeconds, BilledMillionths = o.BilledMillionths, MeteredCause = o.MeteredCause, DrawnMillionths = o.DrawnMillionths, Outcome = o.Outcome,
        Reason = o.Reason, Job = o.Job, Node = o.Node, NodeId = o.NodeId, NodeTenantId = o.NodeTenantId, Device = o.Device, StoppingSince = o.StoppingSince, HeldToNode = o.HeldToNode
    };

    /// <summary>A node as the store answers it: its readings only when asked for them, as the telemetry's index is joined in only then.</summary>
    private static NodeRecord? Copy(NodeRecord? n, bool withReadings = true) => n is null ? null : new NodeRecord
    {
        Id = n.Id, Name = n.Name, AccountId = n.AccountId, KeyHash = n.KeyHash, KeyCreatedAt = n.KeyCreatedAt, KeyRevokedAt = n.KeyRevokedAt, KeyLabel = n.KeyLabel, RegisteredAt = n.RegisteredAt, State = n.State,
        Driver = withReadings ? n.Driver : null, ObservedAt = withReadings ? n.ObservedAt : null, Devices = withReadings ? (JsonArray)n.Devices.DeepClone() : [],
        HostMemoryBytes = withReadings ? n.HostMemoryBytes : null, Build = withReadings ? n.Build : null,
        DownloadBytesPerSecond = withReadings ? n.DownloadBytesPerSecond : null, DownloadMeasuredAt = withReadings ? n.DownloadMeasuredAt : null, LinkMbps = withReadings ? n.LinkMbps : null, FreeDiskBytes = withReadings ? n.FreeDiskBytes : null, ImageBoundBytes = withReadings ? n.ImageBoundBytes : null, ImageRoomBytes = withReadings ? n.ImageRoomBytes : null, JobPort = withReadings && n.JobPort, JobNetwork = withReadings && n.JobNetwork, JobLand = withReadings && n.JobLand, Draining = withReadings && n.Draining, Contract = withReadings ? n.Contract : null, FailedBuild = withReadings ? n.FailedBuild : null, Status = n.Status, TokenHash = n.TokenHash, ExpiresAt = n.ExpiresAt, OnboardedAt = n.OnboardedAt,
        BroughtOnBy = n.BroughtOnBy,
        RetiredAt = n.RetiredAt,
        IdleSince = n.IdleSince,
        Settings = n.Settings,
        SettingsSaid = withReadings ? n.SettingsSaid?.DeepClone() as JsonObject : null
    };

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}

/// <summary>
/// The components' queues: Accounting's to its fake, the market's to its own. Every command the API sends either carries who
/// sent it (Windlet.Ui#48), which the component records in its facts' metadata: one that does not fails the test that sent it.
/// </summary>
public sealed class FakeQueues(FakeAccounting accounting, FakeMarket market, FakeMemorising? memorising = null) : ICommandBus
{
    public Task SendAsync(CloudEventRequest request, string queue)
    {
        var data = request.Data as JsonObject;
        Assert.That(new[] { data?[CommandSender.IdField]?.GetValue<string>(), data?[CommandSender.KindField]?.GetValue<string>() }, Has.None.Null.And.None.Empty,
            $"{request.DataSchema} reaches {queue} without its sender");
        return Route(request, queue);
    }

    private Task Route(CloudEventRequest request, string queue) => queue switch
    {
        "sbq-windlet-accounting" => accounting.SendAsync(request),
        "sbq-windlet-market" => market.Receive(request),
        "sbq-windlet-memorising" when memorising is not null => memorising.Receive(request),
        _ => throw new AssertionException($"no component takes the queue '{queue}'")
    };
}
