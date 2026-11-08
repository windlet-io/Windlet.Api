using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.DataReader.Elastic;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;

namespace Windlet.Tests;

/// <summary>Real handshakes against a socket on this machine: what validates is the platform's TLS and the reader's verdict on it.</summary>
[TestFixture]
public class LogStoreTrustTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly LogFilter AnyFilter = new(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow, [], [], null, null, null);
    private readonly List<string> _files = [];

    [TearDown]
    public void RemoveFiles()
    {
        foreach (var file in _files)
            File.Delete(file);
        _files.Clear();
    }

    private string CaFile(string content)
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, content);
        _files.Add(path);
        return path;
    }

    private static X509Certificate2 Authority(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        return request.CreateSelfSigned(Now.AddDays(-30), Now.AddYears(1));
    }

    private static X509Certificate2 Signed(X509Certificate2 authority, string host, DateTimeOffset? notAfter = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        using var signed = request.Create(authority, Now.AddDays(-10), notAfter ?? Now.AddDays(30), RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }

    private static async Task<bool> ReadsAsync(string link, string caPath)
    {
        var reader = new ElasticLogStoreReader(new AppSettings { LogStore_Link = link, LogStoreCaPath = caPath }, NullLogger<ElasticLogStoreReader>.Instance);
        var (read, _) = await reader.TryGetSummaryAsync(AnyFilter);
        return read;
    }

    [Test]
    public async Task The_store_is_read_when_its_certificate_chains_to_the_ca_and_carries_the_links_name()
    {
        var authority = Authority("store");
        await using var store = new FakeStore(Signed(authority, "localhost"));
        Assert.That(await ReadsAsync($"https://localhost:{store.Port}", CaFile(authority.ExportCertificatePem())), Is.True);
    }

    [Test]
    public async Task A_certificate_from_another_ca_is_refused()
    {
        await using var store = new FakeStore(Signed(Authority("someone else"), "localhost"));
        Assert.That(await ReadsAsync($"https://localhost:{store.Port}", CaFile(Authority("store").ExportCertificatePem())), Is.False);
    }

    [Test]
    public async Task A_certificate_for_another_name_is_refused_though_the_ca_is_right()
    {
        var authority = Authority("store");
        await using var store = new FakeStore(Signed(authority, "not-the-store"));
        Assert.That(await ReadsAsync($"https://localhost:{store.Port}", CaFile(authority.ExportCertificatePem())), Is.False);
    }

    [Test]
    public async Task An_expired_certificate_is_refused()
    {
        var authority = Authority("store");
        await using var store = new FakeStore(Signed(authority, "localhost", Now.AddDays(-1)));
        Assert.That(await ReadsAsync($"https://localhost:{store.Port}", CaFile(authority.ExportCertificatePem())), Is.False);
    }

    [TestCase("")]
    [TestCase("not a certificate")]
    public async Task With_no_readable_ca_the_store_is_refused_rather_than_trusted(string content)
    {
        await using var store = new FakeStore(Signed(Authority("store"), "localhost"));
        Assert.That(await ReadsAsync($"https://localhost:{store.Port}", content.Length == 0 ? "" : CaFile(content)), Is.False);
    }

    [Test]
    public async Task A_plain_http_link_needs_no_ca()
    {
        await using var store = new FakeStore(null);
        Assert.That(await ReadsAsync($"http://localhost:{store.Port}", ""), Is.True);
    }

    [Test]
    public void A_renewed_ca_takes_once_the_file_is_read_again()
    {
        var (before, after) = (Authority("before"), Authority("after"));
        var path = CaFile(before.ExportCertificatePem());
        var clock = new Clock();
        var trust = new LogStoreTrust(path, NullLogger.Instance, clock);
        var renewed = Signed(after, "localhost");
        Assert.That(trust.Accepts(Signed(before, "localhost"), SslPolicyErrors.None), Is.True);

        File.WriteAllText(path, after.ExportCertificatePem());
        Assert.That(trust.Accepts(renewed, SslPolicyErrors.None), Is.False);

        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.That(trust.Accepts(renewed, SslPolicyErrors.None), Is.True);
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    /// <summary>Answers any request with an empty search result, over TLS when given a certificate.</summary>
    private sealed class FakeStore : IAsyncDisposable
    {
        private const string Body = "{}";
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly X509Certificate2? _certificate;
        private readonly Task _serving;

        public FakeStore(X509Certificate2? certificate)
        {
            _certificate = certificate;
            _listener.Start();
            _serving = ServeAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    Stream stream = client.GetStream();
                    if (_certificate is not null)
                    {
                        var tls = new SslStream(stream);
                        await tls.AuthenticateAsServerAsync(_certificate);
                        stream = tls;
                    }
                    await AnswerAsync(stream);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (ObjectDisposedException) when (_stop.IsCancellationRequested)
                {
                    // Stopped between two accepts: the listener is gone, and so is the test.
                    return;
                }
                catch (Exception ex) when (ex is IOException or SocketException or System.Security.Authentication.AuthenticationException)
                {
                    // The reader refused the handshake: what these tests are about.
                }
            }
        }

        private static async Task AnswerAsync(Stream stream)
        {
            var seen = new StringBuilder();
            var buffer = new byte[4096];
            while (!IsWhole(seen.ToString()))
            {
                var count = await stream.ReadAsync(buffer);
                if (count == 0)
                    return;
                seen.Append(Encoding.ASCII.GetString(buffer, 0, count));
            }
            var answer = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nX-Elastic-Product: Elasticsearch\r\nContent-Length: {Body.Length}\r\nConnection: close\r\n\r\n{Body}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(answer));
            await stream.FlushAsync();
        }

        private static bool IsWhole(string request)
        {
            var end = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end < 0)
                return false;
            var header = request[..end].Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
            var length = header is null ? 0 : int.Parse(header["Content-Length:".Length..].Trim());
            return request.Length >= end + 4 + length;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _serving;
        }
    }
}
