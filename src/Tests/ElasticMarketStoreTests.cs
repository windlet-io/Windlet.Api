using System.Text.Json.Nodes;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Contracts.Model;
using Windlet.DataReader.Elastic;

namespace Windlet.Tests;

/// <summary>
/// The adapter over the orders and the nodes Windlet.Synchroniser folds from Windlet.Market's facts, against a fake
/// Elasticsearch: documents in the Synchroniser's shape read as the API's orders and nodes, every search filters by type (and
/// by account where it is one account's), a key found by search is confirmed on the node's own document, a node's readings are
/// joined in from Windlet.Telemetry's index by its id, and a store that cannot answer is never read as "absent".
/// </summary>
[TestFixture]
public class ElasticMarketStoreTests
{
    private ElasticAccountStoreTests.FakeElastic _elastic = null!;
    private ElasticMarketStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _elastic = new ElasticAccountStoreTests.FakeElastic();
        var settings = new AppSettings { PlatformElasticSearchIndex = "windlet-platform-test", TelemetryElasticSearchIndex = "windlet-telemetry-test" };
        var client = new ElasticsearchClient(new ElasticsearchClientSettings(new SingleNodePool(new Uri("http://es.test:9200")),
            new HttpRequestInvoker((_, _) => _elastic)).EnableHttpCompression(false));
        _store = new ElasticMarketStore(settings, NullLogger<ElasticMarketStore>.Instance, client);
    }

    [TearDown]
    public void TearDown() => _elastic.Dispose();

    private static JsonObject Order(string id, string account = "t-1", string phase = "running") => new()
    {
        ["id"] = id, ["docType"] = "Order", ["partition"] = account, ["tenantId"] = account, ["correlationId"] = id, ["cloud"] = "windlet",
        ["size"] = "medium", ["image"] = "ghcr.io/example/train:1", ["deadlineSeconds"] = 600, ["pricePerSecond"] = 0.0001, ["currency"] = "EUR",
        ["phase"] = phase, ["attempt"] = 1, ["queuedAt"] = "2026-10-24T08:00:00Z", ["placedAt"] = "2026-10-24T08:00:05Z", ["startedAt"] = "2026-10-24T08:01:00Z",
        ["job"] = "j-1", ["nodeId"] = "n-1", ["nodeName"] = "lab-a", ["nodeTenantId"] = "t-2", ["device"] = "gpu-0", ["memoryBytes"] = 25769803776L
    };

    private static JsonObject Node(string id, string account = "t-2", string? keyHash = "abc123") => new()
    {
        ["id"] = id, ["docType"] = "Node", ["partition"] = account, ["tenantId"] = account, ["name"] = "lab-a", ["state"] = "up", ["keyHash"] = keyHash,
        ["keyLabel"] = "lab-a", ["keyCreatedAt"] = "2026-10-24T07:00:00Z", ["registeredAt"] = "2026-10-24T06:00:00Z"
    };

    /// <summary>A node's latest readings as Windlet.Telemetry keeps them, under the node's id.</summary>
    private static JsonObject Readings(string nodeId, string devicesJson = "[{\"id\":\"gpu-0\",\"name\":\"a device\",\"availability\":{\"state\":\"free\"}}]") => new()
    {
        ["_id"] = nodeId, ["nodeId"] = nodeId, ["tenantId"] = "t-2", ["node"] = "lab-a", ["driver"] = "580.95", ["devicesJson"] = devicesJson, ["receivedAt"] = "2026-10-24T08:00:00Z"
    };

    [Test]
    public async Task An_order_reads_in_the_Synchronisers_shape_and_its_search_names_the_type_and_the_id()
    {
        _elastic.Hits.Add(Order("o-1"));
        var (read, order) = await _store.TryGetOrderAsync("o-1");
        Assert.That(read, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(order!.Id, Is.EqualTo("o-1"));
            Assert.That(order.AccountId, Is.EqualTo("t-1"), "the ordering account is the document's partition");
            Assert.That(order.Size, Is.EqualTo("medium"));
            Assert.That(order.DeadlineSeconds, Is.EqualTo(600));
            Assert.That(order.Phase, Is.EqualTo("running"));
            Assert.That(order.StartedAt, Is.EqualTo(new DateTime(2026, 10, 24, 8, 1, 0, DateTimeKind.Utc)));
            Assert.That(order.Node, Is.EqualTo("lab-a"));
            Assert.That(order.NodeId, Is.EqualTo("n-1"));
            Assert.That(order.NodeTenantId, Is.EqualTo("t-2"));
            Assert.That(order.Device, Is.EqualTo("gpu-0"));
            Assert.That(order.IsLive, Is.True);
        });
        Assert.That(_elastic.Bodies.Single(), Does.Contain("\"docType.keyword\"").And.Contain("\"Order\"").And.Contain("\"id.keyword\"").And.Contain("\"o-1\""));
    }

    [Test]
    public async Task An_accounts_orders_are_held_to_its_partition_newest_first_and_live_ones_leave_out_the_ended()
    {
        _elastic.Hits.Add(Order("o-2"));
        var (read, orders) = await _store.TryGetOrdersAsync("t-1", null, liveOnly: true, 50);
        Assert.That(read, Is.True);
        Assert.That(orders.Single().Id, Is.EqualTo("o-2"));
        var search = _elastic.Bodies.Single();
        Assert.That(search, Does.Contain("\"partition.keyword\"").And.Contain("\"t-1\"").And.Contain("\"Order\""));
        Assert.That(search, Does.Contain("must_not").And.Contain("\"ended\""), "live: every phase but ended");
        Assert.That(search, Does.Contain("\"queuedAt\"").And.Contain("\"desc\""), "sorted by the index, before the size cuts it");
        Assert.That(search, Does.Contain("\"size\":50"));
    }

    [Test]
    public async Task A_node_reads_its_devices_and_a_key_found_by_search_is_confirmed_on_the_node_itself()
    {
        _elastic.Hits.Add(Node("n-1"));
        _elastic.Docs["t-2:n-1"] = Node("n-1");
        var (read, node) = await _store.TryFindNodeByKeyHashAsync("abc123");
        Assert.That(read, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(node!.Id, Is.EqualTo("n-1"));
            Assert.That(node.AccountId, Is.EqualTo("t-2"));
            Assert.That(node.Name, Is.EqualTo("lab-a"));
            Assert.That(node.State, Is.EqualTo("up"));
            Assert.That(node.KeyCreatedAt, Is.EqualTo(new DateTime(2026, 10, 24, 7, 0, 0, DateTimeKind.Utc)));
            Assert.That(_elastic.Requests.Last(), Does.StartWith("GET /windlet-platform-test/_doc/t-2%3An-1"));
        });

        // The search lags the GET: a key the node no longer holds (revoked, replaced) is no key, whatever the search still says.
        _elastic.Docs["t-2:n-1"] = Node("n-1", keyHash: null);
        Assert.That((await _store.TryFindNodeByKeyHashAsync("abc123")).Node, Is.Null);
        _elastic.Docs.Remove("t-2:n-1");
        Assert.That(await _store.TryFindNodeByKeyHashAsync("abc123"), Is.EqualTo((true, (Contracts.Model.Platform.NodeRecord?)null)));
    }

    [Test]
    public async Task A_node_is_found_by_its_id_whatever_its_account_with_its_key_label_and_when_the_key_was_revoked()
    {
        var revoked = Node("n-1", keyHash: null);
        revoked["keyRevokedAt"] = "2026-10-24T09:00:00Z";
        _elastic.Hits.Add(revoked);
        var (read, node) = await _store.TryGetNodeByIdAsync("n-1");
        Assert.That(read, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That((node!.Id, node.AccountId, node.KeyHash, node.KeyLabel), Is.EqualTo(("n-1", "t-2", (string?)null, (string?)"lab-a")));
            Assert.That((node.KeyCreatedAt, node.KeyRevokedAt), Is.EqualTo(((DateTime?)new DateTime(2026, 10, 24, 7, 0, 0, DateTimeKind.Utc), (DateTime?)new DateTime(2026, 10, 24, 9, 0, 0, DateTimeKind.Utc))));
            Assert.That(_elastic.Bodies.Single(), Does.Contain("\"docType.keyword\"").And.Contain("\"Node\"").And.Contain("\"id.keyword\"").And.Contain("\"n-1\""));
        });
        _elastic.Hits.Clear();
        Assert.That(await _store.TryGetNodeByIdAsync("n-9"), Is.EqualTo((true, (Contracts.Model.Platform.NodeRecord?)null)));
    }

    [Test]
    public async Task A_fleet_node_reads_its_status_on_the_market_and_while_onboarding_its_tokens_hash_and_expiry()
    {
        var onboarding = Node("n-1", account: "fleet-001", keyHash: null);
        onboarding["status"] = "onboarding";
        onboarding["tokenHash"] = "def456";
        onboarding["expiresAt"] = "2026-10-24T09:00:00Z";
        _elastic.Hits.Add(onboarding);
        var (read, node) = await _store.TryGetNodeAsync("fleet-001", "lab-a");
        Assert.That(read, Is.True);
        Assert.That((node!.Status, node.TokenHash, node.ExpiresAt, node.KeyHash, node.OnMarket),
            Is.EqualTo(((string?)"onboarding", (string?)"def456", (DateTime?)new DateTime(2026, 10, 24, 9, 0, 0, DateTimeKind.Utc), (string?)null, false)));
        Assert.That(ElasticMarketStore.ToNode(new PlatformDocument { Id = "n-2", Name = "cam-01", Partition = "t-2" }).OnMarket, Is.True, "a node registered on an account has no status and is on the market");
    }

    [Test]
    public void An_orders_attempts_its_nodes_failed_are_read_from_its_document()
    {
        var order = ElasticMarketStore.ToOrder(new PlatformDocument
        {
            Id = "o-1", Partition = "t-1", Attempt = 2, RequeuedAt = new DateTime(2026, 10, 30, 9, 0, 20, DateTimeKind.Utc),
            AttemptsJson = """[{"attempt":1,"reason":"the node that ran it was lost","ended_at":"2026-10-30T09:00:20Z","node_id":"n-1"}]"""
        });
        Assert.That(order.Attempts.Single(), Is.EqualTo(new Contracts.Model.Platform.OrderAttempt(1, "the node that ran it was lost", new DateTime(2026, 10, 30, 9, 0, 20, DateTimeKind.Utc), "n-1")));
        Assert.That((order.Attempt, order.RequeuedAt), Is.EqualTo((2, (DateTime?)new DateTime(2026, 10, 30, 9, 0, 20, DateTimeKind.Utc))));
    }

    [Test]
    public async Task A_nodes_readings_are_its_latest_in_the_telemetry_and_a_node_never_heard_has_none()
    {
        _elastic.Hits.Add(Node("n-1"));
        _elastic.Hits.Add(Node("n-2"));
        var giving = Readings("n-1");
        giving["hostMemoryBytes"] = 31586676736L;
        giving["build"] = "9a2921af55229be51762db476cc1422b2b3bffb5";
        _elastic.HitsIn["windlet-telemetry-test"] = [giving];
        var (read, nodes) = await _store.TryGetAllNodesAsync();
        Assert.That(read, Is.True);
        var heard = nodes.Single(n => n.Id == "n-1");
        Assert.Multiple(() =>
        {
            Assert.That(heard.Driver, Is.EqualTo("580.95"));
            Assert.That(heard.HostMemoryBytes, Is.EqualTo(31586676736L), "the host memory its jobs share");
            Assert.That(nodes.Single(n => n.Id == "n-2").HostMemoryBytes, Is.Null);
            Assert.That((heard.Build, nodes.Single(n => n.Id == "n-2").Build), Is.EqualTo(("9a2921af55229be51762db476cc1422b2b3bffb5", (string?)null)), "the build its readings said, none for a node never heard");
            Assert.That(heard.ObservedAt, Is.EqualTo(new DateTime(2026, 10, 24, 8, 0, 0, DateTimeKind.Utc)), "when the edge took them");
            Assert.That(heard.Devices.Single()!["id"]!.GetValue<string>(), Is.EqualTo("gpu-0"));
            Assert.That(nodes.Single(n => n.Id == "n-2").ObservedAt, Is.Null);
            Assert.That(nodes.Single(n => n.Id == "n-2").Devices, Is.Empty);
        });
        Assert.That(_elastic.Requests.Last(), Does.StartWith("POST /windlet-telemetry-test/_search"));
        Assert.That(_elastic.Bodies.Last(), Does.Contain("\"ids\"").And.Contain("\"n-1\"").And.Contain("\"n-2\""), "by the nodes' ids");
    }

    [Test]
    public async Task The_telemetrys_pulse_is_read_by_its_id_and_none_yet_is_an_answer()
    {
        Assert.That(await _store.TryGetTelemetryPulseAsync(), Is.EqualTo((true, (Contracts.TelemetryPulse?)null)));
        _elastic.Docs["pulse"] = new JsonObject { ["pulseAt"] = "2026-10-24T08:00:10Z", ["caughtUp"] = true };
        Assert.That((await _store.TryGetTelemetryPulseAsync()).Pulse, Is.EqualTo(new Contracts.TelemetryPulse(new DateTime(2026, 10, 24, 8, 0, 10, DateTimeKind.Utc), true)));
        Assert.That(_elastic.Requests.Last(), Does.StartWith("GET /windlet-telemetry-test/_doc/pulse"));
    }

    [Test]
    public async Task Every_live_order_reads_oldest_first_with_its_floors()
    {
        var older = Order("o-1");
        older["computeApi"] = "cuda";
        older["computeVersion"] = "12.4";
        older["hostMemoryBytes"] = 68719476736L;
        _elastic.Hits.Add(Order("o-2"));
        _elastic.Hits.Add(older);
        var (read, orders) = await _store.TryGetLiveOrdersAsync();
        Assert.That(read, Is.True);
        Assert.That(orders.Select(o => o.Id), Is.EqualTo(new[] { "o-1", "o-2" }), "the index answers newest first");
        Assert.That((orders[0].MemoryBytes, orders[0].ComputeApi, orders[0].ComputeVersion, orders[0].HostMemoryBytes), Is.EqualTo((25769803776L, "cuda", "12.4", (long?)68719476736L)));
        Assert.That(orders[1].HostMemoryBytes, Is.Null, "a size with no host floor");
        Assert.That(_elastic.Bodies.Single(), Does.Contain("must_not").And.Contain("\"ended\"").And.Not.Contain("partition.keyword"), "every account's");
    }

    [Test]
    public async Task A_telemetry_that_does_not_answer_fails_only_the_reads_that_show_readings()
    {
        _elastic.Hits.Add(Node("n-1"));
        _elastic.FailingIndex = "windlet-telemetry-test";
        Assert.That((await _store.TryGetNodeAsync("t-2", "lab-a")).Node?.Id, Is.EqualTo("n-1"), "a node's key and state are the index's: a fact's door, a revoke, the account");
        Assert.That((await _store.TryGetNodesAsync("t-2")).Nodes.Single().Id, Is.EqualTo("n-1"));
        Assert.That(_elastic.Requests.Any(r => r.Contains("windlet-telemetry-test")), Is.False, "nor asked");

        Assert.That((await _store.TryGetNodeAsync("t-2", "lab-a", withReadings: true)).Success, Is.False, "devices it cannot read are no verdict");
        Assert.That((await _store.TryGetNodesAsync("t-2", withReadings: true)).Success, Is.False);
        Assert.That((await _store.TryGetAllNodesAsync()).Success, Is.False);
        Assert.That((await _store.TryGetKeyedNodesAsync()).Success, Is.False, "the menu reads the devices");
    }

    [Test]
    public async Task Devices_the_telemetry_cannot_parse_read_as_none_and_a_failing_store_is_no_verdict()
    {
        _elastic.Hits.Add(Node("n-1"));
        _elastic.HitsIn["windlet-telemetry-test"] = [Readings("n-1", "not json")];
        Assert.That((await _store.TryGetNodeAsync("t-2", "lab-a", withReadings: true)).Node!.Devices, Is.Empty);

        _elastic.Failing = true;
        Assert.That((await _store.TryGetOrderAsync("o-1")).Success, Is.False);
        Assert.That((await _store.TryGetOrdersAsync("t-1", null, false, 10)).Success, Is.False);
        Assert.That((await _store.TryGetOrdersOnNodeAsync("n-1", 10)).Success, Is.False);
        Assert.That((await _store.TryGetLivePlacedOrdersAsync()).Success, Is.False);
        Assert.That((await _store.TryGetNodesAsync("t-2")).Success, Is.False);
        Assert.That((await _store.TryGetNodeAsync("t-2", "lab-a")).Success, Is.False);
        Assert.That((await _store.TryFindNodeByKeyHashAsync("abc123")).Success, Is.False);
        Assert.That((await _store.TryGetKeyedNodesAsync()).Success, Is.False);
        Assert.That((await _store.TryGetLiveOrdersAsync()).Success, Is.False);
        Assert.That((await _store.TryGetAllNodesAsync()).Success, Is.False);
        Assert.That((await _store.TryGetTelemetryPulseAsync()).Success, Is.False);
    }
}
