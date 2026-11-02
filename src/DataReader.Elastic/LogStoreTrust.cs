using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;

namespace Windlet.DataReader.Elastic;

/// <summary>
/// Decides whether what answered on the log store's link is the log store: its certificate has to chain to the CA mounted at
/// the path given and to carry the link's host name. A CA that cannot be read refuses the connection. The file is read again
/// on a short TTL, so a renewed CA takes without a restart.
/// </summary>
internal sealed class LogStoreTrust(string caPath, ILogger logger, TimeProvider clock)
{
    private static readonly TimeSpan ReadAgainAfter = TimeSpan.FromMinutes(5);

    private readonly Lock _lock = new();
    private X509Certificate2? _ca;
    private DateTimeOffset _readAgainAt = DateTimeOffset.MinValue;

    internal bool Accepts(X509Certificate? certificate, SslPolicyErrors errors)
    {
        // The platform has judged the host name. Its chain error is expected, the CA being private: judged below instead.
        if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
            return false;
        var ca = Ca();
        if (ca is null)
            return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        using var presented = new X509Certificate2(certificate);
        return chain.Build(presented);
    }

    private X509Certificate2? Ca()
    {
        lock (_lock)
        {
            if (clock.GetUtcNow() < _readAgainAt)
                return _ca;
            try
            {
                _ca = X509CertificateLoader.LoadCertificateFromFile(caPath);
                _readAgainAt = clock.GetUtcNow() + ReadAgainAfter;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The log store's CA could not be read from {Path}: the store is refused", caPath);
                _ca = null;
            }
            return _ca;
        }
    }
}
