using System.Net;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// An image reference read as Windlet.Node's src/image.rs reads it, on the same cases: whether it reads as Docker's grammar
/// at all, and its registry, which the first path component names only when it has a dot or a colon, is localhost, or has an
/// uppercase letter; one on a local address is refused at run-job.
/// </summary>
[TestFixture]
public class ImageRegistryTests
{
    private const string Digest = "sha256:6f8a2e3c9d1b4a5f7e0c2d4b6a8f1e3c5d7b9a0f2e4c6d8b1a3f5e7c9d0b2a4f";

    [TestCase("busybox")]
    [TestCase("busybox:1.36")]
    [TestCase("library/busybox:latest")]
    [TestCase("ghcr.io/example/train:1")]
    [TestCase("nvcr.io/nvidia/pytorch:24.01-py3")]
    [TestCase("localhost:5000/a/b:tag")]
    [TestCase("Registry.Example.com:443/x/y")]
    [TestCase("[::1]:5000/x")]
    [TestCase("a__b/c-d--e/f.g_h:V_1.2-rc")]
    [TestCase("ghcr.io/example/train@" + Digest)]
    [TestCase("train:1@" + Digest)]
    [TestCase("localhost:5000")]
    public void A_reference_reads_as_dockers_with_its_registry_path_tag_and_digest(string reference) =>
        Assert.That(ImageRegistry.Readable(reference), Is.True);

    [TestCase("")]
    [TestCase("Busybox")]
    [TestCase("ghcr.io/Example/train")]
    [TestCase("busybox:")]
    [TestCase(":tag")]
    [TestCase("a//b")]
    [TestCase("a/")]
    [TestCase("/a")]
    [TestCase("a b")]
    [TestCase("a\nb")]
    [TestCase("a\u001b[31m")]
    [TestCase("a:tag:more")]
    [TestCase("a:ta g")]
    [TestCase("a:-tag")]
    [TestCase("-a")]
    [TestCase("a-")]
    [TestCase("a..b")]
    [TestCase("a___b")]
    [TestCase("@" + Digest)]
    [TestCase("a@sha256:abc")]
    [TestCase("a@sha256")]
    [TestCase("a@1sha:6f8a2e3c9d1b4a5f7e0c2d4b6a8f1e3c")]
    [TestCase("6f8a2e3c9d1b4a5f7e0c2d4b6a8f1e3c5d7b9a0f2e4c6d8b1a3f5e7c9d0b2a4f")]
    [TestCase("bad_host.example.com:x/a")]
    [TestCase("-host.example.com/a")]
    [TestCase("[::1/a")]
    [TestCase("localhost.:5000/x")]
    [TestCase("127.0.0.1.:5000/x")]
    [TestCase("ghcr.io./x")]
    public void Anything_else_is_refused_before_its_registry_is_read(string reference) =>
        Assert.That(ImageRegistry.Readable(reference), Is.False);

    [Test]
    public void A_name_and_a_tag_read_up_to_the_nodes_lengths()
    {
        Assert.That(ImageRegistry.Readable("a:" + new string('t', 128)), Is.True);
        Assert.That(ImageRegistry.Readable("a:" + new string('t', 129)), Is.False);
        Assert.That(ImageRegistry.Readable(new string('a', 255)), Is.True);
        Assert.That(ImageRegistry.Readable(new string('a', 256)), Is.False);
    }

    [TestCase("ubuntu", "docker.io")]
    [TestCase("ubuntu:24.04", "docker.io")]
    [TestCase("library/ubuntu", "docker.io")]
    [TestCase("user/repo:1", "docker.io")]
    [TestCase("localhost:5000", "docker.io")]
    [TestCase("index.docker.io/library/ubuntu", "docker.io")]
    [TestCase("registry-1.docker.io/user/repo", "docker.io")]
    [TestCase("Docker.IO/user/repo", "docker.io")]
    [TestCase("ghcr.io/example/train:1", "ghcr.io")]
    [TestCase("nvcr.io/nvidia/pytorch:24.01-py3", "nvcr.io")]
    [TestCase("localhost/x", "localhost")]
    [TestCase("localhost:5000/x", "localhost:5000")]
    [TestCase("[::1]:5000/x", "[::1]:5000")]
    [TestCase("registry.example:443/x/y", "registry.example:443")]
    [TestCase("ghcr.io/x@" + Digest, "ghcr.io")]
    [TestCase("x@" + Digest, "docker.io")]
    public void A_reference_names_its_registry_as_docker_and_the_node_do(string reference, string registry) =>
        Assert.That(ImageRegistry.Of(reference), Is.EqualTo(registry));

    [TestCase("localhost/x")]
    [TestCase("localhost:5000/x")]
    [TestCase("registry.localhost/x")]
    [TestCase("LOCALHOST:5000/x")]
    [TestCase("[::1]:5000/x")]
    [TestCase("[::1]/x")]
    [TestCase("[::]:5000/x")]
    [TestCase("[fd00::1]:5000/x")]
    [TestCase("[fe80::1]/x")]
    [TestCase("[::ffff:127.0.0.1]:5000/x")]
    [TestCase("[::ffff:7f00:1]:5000/x")]
    [TestCase("[::ffff:10.0.0.1]/x")]
    [TestCase("127.0.0.1:5000/x")]
    [TestCase("127.1.2.3/x")]
    [TestCase("10.1.2.3:5000/x")]
    [TestCase("172.16.0.1/x")]
    [TestCase("172.31.255.255/x")]
    [TestCase("192.168.1.1:5000/x")]
    [TestCase("169.254.169.254/x")]
    [TestCase("0.0.0.0:5000/x")]
    [TestCase("100.64.0.1/x")]
    public void A_registry_on_localhost_or_a_loopback_private_or_link_local_address_is_local(string reference) =>
        Assert.That(ImageRegistry.IsLocal(ImageRegistry.Of(reference)), Is.True);

    [TestCase("busybox")]
    [TestCase("user/repo")]
    [TestCase("ghcr.io/example/train:1")]
    [TestCase("quay.io/x")]
    [TestCase("registry.example/x")]
    [TestCase("registry.example:5000/x")]
    [TestCase("172.32.0.1/x")]
    [TestCase("[2001:db8::1]:5000/x")]
    [TestCase("localhost.example/x")]
    public void A_registry_by_name_or_on_a_public_address_is_not_local(string reference) =>
        Assert.That(ImageRegistry.IsLocal(ImageRegistry.Of(reference)), Is.False);

    [TestCase("127.0.0.1")]
    [TestCase("127.255.255.254")]
    [TestCase("10.0.0.1")]
    [TestCase("172.16.0.1")]
    [TestCase("172.31.0.1")]
    [TestCase("192.168.0.1")]
    [TestCase("169.254.169.254")]
    [TestCase("0.0.0.0")]
    [TestCase("0.1.2.3")]
    [TestCase("100.64.0.1")]
    [TestCase("100.127.255.255")]
    [TestCase("255.255.255.255")]
    [TestCase("224.0.0.1")]
    [TestCase("192.0.0.8")]
    [TestCase("240.0.0.1")]
    [TestCase("::")]
    [TestCase("::1")]
    [TestCase("fc00::1")]
    [TestCase("fdff::1")]
    [TestCase("fe80::1")]
    [TestCase("febf::1")]
    [TestCase("fec0::1")]
    [TestCase("ff02::1")]
    [TestCase("::ffff:127.0.0.1")]
    [TestCase("::ffff:192.168.1.1")]
    [TestCase("::ffff:169.254.169.254")]
    [TestCase("::127.0.0.1")]
    [TestCase("64:ff9b::10.0.0.1")]
    public void An_address_that_is_loopback_private_link_local_cgnat_unspecified_multicast_or_reserved_is_not_public(string address) =>
        Assert.That(ImageRegistry.IsPublic(IPAddress.Parse(address)), Is.False);

    [TestCase("203.0.113.10")]
    [TestCase("172.32.0.1")]
    [TestCase("100.128.0.1")]
    [TestCase("8.8.8.8")]
    [TestCase("2001:db8::1")]
    [TestCase("2606:4700::1")]
    [TestCase("::ffff:203.0.113.10")]
    [TestCase("64:ff9b::203.0.113.10")]
    public void Any_other_address_is_public(string address) =>
        Assert.That(ImageRegistry.IsPublic(IPAddress.Parse(address)), Is.True);
}
