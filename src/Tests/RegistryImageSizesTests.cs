using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Contracts.Model;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>The registry's manifests read for an image's size: a manifest's layers summed, an index's linux/amd64 one, and null on anything else.</summary>
[TestFixture]
public class RegistryImageSizesTests
{
    private const string Host = "registry.windlet.test";
    private const string Image = $"{Host}/acct/qwen:1";
    private static readonly string Amd64 = "sha256:" + new string('a', 64);

    private sealed class Registry : HttpMessageHandler
    {
        public Dictionary<string, (string Type, string Body)> Manifests { get; } = new(StringComparer.Ordinal);
        public List<HttpRequestMessage> Asked { get; } = [];
        public bool Drops { get; init; }
        public bool Stalls { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            if (!Manifests.TryGetValue(request.RequestUri!.AbsolutePath, out var manifest))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            HttpContent content = Drops ? new StreamContent(new Dropped()) : Stalls ? new StreamContent(new Stalled()) : new StringContent(manifest.Body, Encoding.UTF8, manifest.Type);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class Dropped : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("the connection dropped mid-body");
    }

    private sealed class Stalled : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private static RegistryImageSizes Sizes(Registry registry, TimeSpan? wait = null)
    {
        var key = Path.Combine(Path.GetTempPath(), $"windlet-registry-sizes-{Guid.NewGuid():N}.pem");
        File.WriteAllText(key, WindletServerFactory.RegistryKey.ExportPkcs8PrivateKeyPem());
        var settings = new AppSettings { Registry = new RegistrySettings { Host = Host, SigningKeyFile = key } };
        return new RegistryImageSizes(settings, new RegistryTokens(settings), new HttpClient(registry), NullLogger<RegistryImageSizes>.Instance, wait);
    }

    private static string Manifest(params long[] layers) =>
        "{\"schemaVersion\":2,\"mediaType\":\"application/vnd.oci.image.manifest.v1+json\",\"config\":{\"size\":7023},\"layers\":["
        + string.Join(",", layers.Select(l => $"{{\"size\":{l}}}")) + "]}";

    [Test]
    public async Task A_manifests_layers_are_summed_asked_with_a_pull_of_that_repository()
    {
        var registry = new Registry();
        registry.Manifests["/v2/acct/qwen/manifests/1"] = ("application/vnd.oci.image.manifest.v1+json", Manifest(5_000_000_000, 4_050_000_000));

        Assert.That(await Sizes(registry).TryGetBytesAsync(Image), Is.EqualTo(9_050_000_000L), "the layers, not the config");
        var asked = registry.Asked.Single();
        Assert.That(asked.RequestUri!.ToString(), Is.EqualTo($"https://{Host}/v2/acct/qwen/manifests/1"));
        Assert.That(asked.Headers.Authorization!.Scheme, Is.EqualTo("Bearer"));
        Assert.That(asked.Headers.Accept.Select(a => a.MediaType), Does.Contain("application/vnd.oci.image.index.v1+json"));
    }

    [Test]
    public async Task An_index_is_read_through_its_linux_amd64_manifest_and_a_digest_names_the_manifest()
    {
        var registry = new Registry();
        var index = "{\"schemaVersion\":2,\"manifests\":[{\"digest\":\"sha256:" + new string('b', 64) + "\",\"platform\":{\"os\":\"linux\",\"architecture\":\"arm64\"}},"
            + "{\"digest\":\"" + Amd64 + "\",\"platform\":{\"os\":\"linux\",\"architecture\":\"amd64\"}}]}";
        var digest = "sha256:" + new string('c', 64);
        registry.Manifests[$"/v2/acct/qwen/manifests/{digest}"] = ("application/vnd.oci.image.index.v1+json", index);
        registry.Manifests[$"/v2/acct/qwen/manifests/{Amd64}"] = ("application/vnd.oci.image.manifest.v1+json", Manifest(100, 200));

        Assert.That(await Sizes(registry).TryGetBytesAsync($"{Host}/acct/qwen@{digest}"), Is.EqualTo(300L));
    }

    [TestCase("not json")]
    [TestCase("{\"layers\":[{\"size\":\"big\"}]}")]
    [TestCase("{\"layers\":[]}")]
    [TestCase("{\"layers\":[{\"size\":0}]}")]
    [TestCase("{\"manifests\":[{\"digest\":\"sha256:x\",\"platform\":{\"os\":\"windows\",\"architecture\":\"amd64\"}}]}")]
    public async Task A_manifest_that_does_not_tell_a_size_tells_none(string body)
    {
        var registry = new Registry();
        registry.Manifests["/v2/acct/qwen/manifests/1"] = ("application/json", body);
        Assert.That(await Sizes(registry).TryGetBytesAsync(Image), Is.Null);
    }

    [Test]
    public async Task A_registry_that_drops_the_connection_mid_manifest_tells_none()
    {
        var registry = new Registry { Drops = true };
        registry.Manifests["/v2/acct/qwen/manifests/1"] = ("application/vnd.oci.image.manifest.v1+json", Manifest(100));
        Assert.That(await Sizes(registry).TryGetBytesAsync(Image), Is.Null, "the order is taken as before, never a 500");
    }

    [Test]
    public async Task A_registry_that_stalls_mid_manifest_tells_none_within_the_wait()
    {
        var registry = new Registry { Stalls = true };
        registry.Manifests["/v2/acct/qwen/manifests/1"] = ("application/vnd.oci.image.manifest.v1+json", Manifest(100));
        var sizing = Sizes(registry, TimeSpan.FromMilliseconds(200)).TryGetBytesAsync(Image);
        Assert.That(await Task.WhenAny(sizing, Task.Delay(TimeSpan.FromSeconds(10))), Is.SameAs(sizing), "run-job is never held past the wait");
        Assert.That(await sizing, Is.Null);
    }

    [Test]
    public async Task An_image_the_registry_does_not_hold_tells_none()
    {
        Assert.That(await Sizes(new Registry()).TryGetBytesAsync(Image), Is.Null);
    }

    [TestCase("registry.windlet.io/a/b:1.2", "1.2")]
    [TestCase("registry.windlet.io/a/b", "latest")]
    [TestCase("localhost:5187/a/b", "latest")]
    [TestCase("localhost:5187/a/b@sha256:abc", "sha256:abc")]
    public void A_reference_names_its_digest_else_its_tag_else_latest(string reference, string named)
    {
        Assert.That(RegistryImageSizes.Reference(reference), Is.EqualTo(named));
    }
}
