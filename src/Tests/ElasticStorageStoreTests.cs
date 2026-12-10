using System.Text.Json.Nodes;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.DataReader.Elastic;

namespace Windlet.Tests;

[TestFixture]
public class ElasticStorageStoreTests
{
    private ElasticAccountStoreTests.FakeElastic _elastic = null!;
    private ElasticStorageStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _elastic = new ElasticAccountStoreTests.FakeElastic();
        var settings = new AppSettings { PlatformElasticSearchIndex = "windlet-platform-test" };
        var client = new ElasticsearchClient(new ElasticsearchClientSettings(new SingleNodePool(new Uri("http://es.test:9200")),
            new HttpRequestInvoker((_, _) => _elastic)).EnableHttpCompression(false));
        _store = new ElasticStorageStore(settings, NullLogger<ElasticStorageStore>.Instance, client);
    }

    [TearDown]
    public void TearDown() => _elastic.Dispose();

    private static List<string> Filters(string body)
    {
        var filter = JsonNode.Parse(body)!["query"]!["bool"]!["filter"]!;
        return filter is JsonArray all ? all.Select(f => f!.ToJsonString()).ToList() : [filter.ToJsonString()];
    }

    private static string Term(string field, string value) => new JsonObject { ["term"] = new JsonObject { [field] = new JsonObject { ["value"] = value } } }.ToJsonString();

    [TestCase(null, null)]
    [TestCase("data/", null)]
    [TestCase(null, "data/a.bin")]
    [TestCase("data/", "data/a.bin")]
    public async Task A_listing_is_held_to_the_account_and_its_objects_whatever_prefix_or_after_it_names(string? prefix, string? after)
    {
        var (read, _) = await _store.TryListObjectsAsync("t-1", prefix, after, 10);
        Assert.That(read, Is.True);
        var filters = Filters(_elastic.Bodies.Single());
        Assert.Multiple(() =>
        {
            Assert.That(filters, Does.Contain(Term("partition.keyword", "t-1")));
            Assert.That(filters, Does.Contain(Term("docType.keyword", DocTypes.StorageObject)));
            Assert.That(filters.Any(f => f.Contains("\"prefix\"") && f.Contains("data/")), Is.EqualTo(prefix is not null));
            Assert.That(filters.Any(f => f.Contains("\"range\"") && f.Contains("data/a.bin")), Is.EqualTo(after is not null));
            Assert.That(filters, Has.Count.EqualTo(2 + (prefix is null ? 0 : 1) + (after is null ? 0 : 1)));
        });
    }

    [Test]
    public async Task The_orders_bytes_are_the_accounts_own_stored_outputs_and_the_results_set_on_any_of_its_orders()
    {
        var (read, _) = await _store.TryGetOrderBytesAsync("t-1");
        Assert.That(read, Is.True);
        Assert.That(_elastic.Bodies, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(Filters(_elastic.Bodies[0]), Is.EquivalentTo(new[] { Term("partition.keyword", "t-1"), Term("docType.keyword", DocTypes.Order), Term("outputState.keyword", OutputStates.Stored) }));
            Assert.That(_elastic.Bodies[0].ToString(), Does.Contain("outputBytes"));
            Assert.That(Filters(_elastic.Bodies[1]), Is.EquivalentTo(new[] { Term("partition.keyword", "t-1"), Term("docType.keyword", DocTypes.Order) }));
            Assert.That(_elastic.Bodies[1].ToString(), Does.Contain("resultsBytes"));
        });
    }

    [Test]
    public async Task The_outputs_are_listed_from_the_accounts_own_stored_outputs_alone_newest_first()
    {
        _elastic.Hits.Add(new JsonObject { ["partition"] = "t-1", ["id"] = "o-1", ["docType"] = DocTypes.Order, ["outputState"] = OutputStates.Stored, ["outputBytes"] = 3,
            ["outputFilesJson"] = """[{"Path":"run/checkpoint.pt","Bytes":2},{"Path":"losses.json","Bytes":1}]""", ["outputFileCount"] = 3 });
        var (read, outputs) = await _store.TryListOutputsAsync("t-1", 2);
        Assert.That(read, Is.True);
        Assert.That(outputs.Select(o => (o.Order, o.Bytes)), Is.EqualTo(new[] { ("o-1", 3L) }));
        Assert.That(outputs[0].Files, Is.EqualTo(new[] { new OutputFile("run/checkpoint.pt", 2), new OutputFile("losses.json", 1) }), "its files as the node listed them, read in the same search (Windlet.Ui#220)");
        Assert.That(outputs[0].FilesTruncated, Is.True, "two listed of three");
        var body = JsonNode.Parse(_elastic.Bodies.Single())!;
        Assert.That(Filters(body.ToJsonString()), Is.EquivalentTo(new[]
        {
            Term("partition.keyword", "t-1"), Term("docType.keyword", DocTypes.Order), Term("outputState.keyword", OutputStates.Stored)
        }), "another account's order ids never listed (Windlet.Ui#215)");
        Assert.That(body["sort"]!.ToJsonString(), Does.Contain("placedAt").And.Contain("desc").And.Not.Contain("outputAt"), "never outputAt, text in an index older than it (Windlet.Ui#215)");
        Assert.That(body["size"]!.GetValue<int>(), Is.EqualTo(2), "the index cuts the list after sorting it, never before");
    }

    [Test]
    public async Task The_objects_bytes_are_summed_over_the_accounts_own_objects_alone()
    {
        var (read, _) = await _store.TryGetObjectBytesAsync("t-1");
        Assert.That(read, Is.True);
        Assert.That(Filters(_elastic.Bodies.Single()), Is.EquivalentTo(new[] { Term("partition.keyword", "t-1"), Term("docType.keyword", DocTypes.StorageObject) }));
    }
}
