using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Contracts.Model;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// The build every node is wanted on, read from Windlet.Node's release store (Windlet.Ui#34): its latest, a sha, read at most once every few
/// minutes; what it last read held while the store fails or answers no sha; none when no store is configured.
/// </summary>
[TestFixture]
public class NodeReleasesTests
{
    private const string First = "9a2921af55229be51762db476cc1422b2b3bffb5";
    private const string Second = "491e148aaaea331f19fddc38729f860a455a23d5";

    private sealed class Store : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Answer { get; set; } = () => new HttpResponseMessage(HttpStatusCode.NotFound);
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.ToString());
            return Task.FromResult(Answer());
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private Store _store = null!;
    private Clock _clock = null!;
    private NodeReleases _releases = null!;

    [SetUp]
    public void SetUp()
    {
        _store = new Store();
        _clock = new Clock(new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero));
        _releases = new NodeReleases(new AppSettings { NodeReleasesUrl = "https://releases.test/windlet-node/", MemberReleasesUrl = "https://releases.test/windlet-node/" }, new HttpClient(_store), _clock, NullLogger<NodeReleases>.Instance);
    }

    [TearDown]
    public void TearDown() => _store.Dispose();

    [Test]
    public async Task The_latest_is_read_once_and_held_for_a_few_minutes()
    {
        _store.Answer = () => Text(First + "\n");
        Assert.That(await _releases.TryGetWantedBuildAsync(2), Is.EqualTo(First));
        Assert.That(_store.Asked, Is.EqualTo(new[] { "https://releases.test/windlet-node/latest" }));

        _store.Answer = () => Text(Second);
        _clock.Advance(NodeReleases.Fresh - TimeSpan.FromSeconds(1));
        Assert.That(await _releases.TryGetWantedBuildAsync(2), Is.EqualTo(First), "read at the API's pace, never at the readings'");
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(await _releases.TryGetWantedBuildAsync(2), Is.EqualTo(Second));
        Assert.That(_store.Asked, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task A_store_that_fails_or_names_no_sha_leaves_the_last_build_and_is_tried_again_later()
    {
        Assert.That(await _releases.TryGetWantedBuildAsync(2), Is.Null, "nothing read yet: no build wanted");
        _clock.Advance(NodeReleases.Fresh);
        _store.Answer = () => Text(First);
        Assert.That(await _releases.TryGetWantedBuildAsync(2), Is.EqualTo(First));

        foreach (var answer in new Func<HttpResponseMessage>[]
                 {
                     () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), () => Text("v1.2"), () => Text(First.ToUpperInvariant()),
                     () => Text(new string('a', 4096)), () => throw new HttpRequestException("no route")
                 })
        {
            _store.Answer = answer;
            _clock.Advance(NodeReleases.Fresh);
            Assert.That(await _releases.TryGetWantedBuildAsync(2), Is.EqualTo(First));
        }
    }

    [Test]
    public async Task A_member_is_wanted_windlet_nodes_latest_and_windlet_node_its_own_each_read_and_held_apart()
    {
        _store.Answer = () => Text(First);
        Assert.That(await _releases.TryGetWantedBuildAsync(2), Is.EqualTo(First));
        _store.Answer = () => Text(Second);
        Assert.That(await _releases.TryGetWantedBuildAsync(3), Is.EqualTo(Second));
        Assert.That(await _releases.TryGetWantedBuildAsync(2), Is.EqualTo(First), "each store's latest is held on its own");
        Assert.That(_store.Asked, Is.EqualTo(new[] { "https://releases.test/windlet-node/latest", "https://releases.test/windlet-node/latest" }));
    }

    [Test]
    public async Task No_store_configured_wants_no_build()
    {
        var none = new NodeReleases(new AppSettings { NodeReleasesUrl = "", MemberReleasesUrl = "" }, new HttpClient(_store), _clock, NullLogger<NodeReleases>.Instance);
        Assert.That(await none.TryGetWantedBuildAsync(2), Is.Null);
        Assert.That(await none.TryGetWantedBuildAsync(3), Is.Null);
        Assert.That(_store.Asked, Is.Empty);
    }
}
