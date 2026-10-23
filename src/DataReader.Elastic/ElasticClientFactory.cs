using Contracts.Model;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography.X509Certificates;

namespace DataReader.Elastic;

/// <summary>
/// Creates <see cref="ElasticsearchClient"/> instances. The CA certificate is re-read from disk on
/// a short TTL so consumers recover after ECK rotates the Elasticsearch CA without a pod restart.
/// </summary>
internal static class ElasticClientFactory
{
    private const string CaCertPath = "/etc/ssl/certs/elasticsearch-ca.crt";
    private static readonly TimeSpan CertCacheTtl = TimeSpan.FromMinutes(5);

    private static X509Certificate2? _cachedCert;
    private static DateTime _certCacheExpiry = DateTime.MinValue;
    private static readonly Lock CertLock = new();

    internal static ElasticsearchClient Create(AppSettings settings, ILogger logger)
    {
        var connectionSettings = new ElasticsearchClientSettings(new Uri(settings.ElasticSearch_Link))
            .Authentication(new BasicAuthentication(settings.ElasticSearchUsername, settings.ElasticSearchPassword))
            .ServerCertificateValidationCallback((_, _, chain, _) =>
            {
                var ca = GetCaCert(logger);
                if (ca == null) return true; // cert file missing — skip validation, log already emitted
                return chain.ChainElements.Cast<X509ChainElement>().Any(x => x.Certificate.Thumbprint == ca.Thumbprint);
            });

        return new ElasticsearchClient(connectionSettings);
    }

    private static X509Certificate2? GetCaCert(ILogger logger)
    {
        if (DateTime.UtcNow < _certCacheExpiry && _cachedCert != null)
            return _cachedCert;

        lock (CertLock)
        {
            if (DateTime.UtcNow < _certCacheExpiry && _cachedCert != null)
                return _cachedCert;

            _cachedCert = null;
            _certCacheExpiry = DateTime.MinValue;

            try
            {
                if (!File.Exists(CaCertPath))
                {
                    logger.LogError("Elasticsearch CA certificate not found at {Path}. TLS validation will be skipped.", CaCertPath);
                    return null;
                }

                var cert = X509CertificateLoader.LoadCertificateFromFile(CaCertPath);
                logger.LogInformation("Loaded Elasticsearch CA certificate from {Path} (expires {Expiry})",
                    CaCertPath, cert.GetExpirationDateString());

                _cachedCert = cert;
                _certCacheExpiry = DateTime.UtcNow.Add(CertCacheTtl);
                return _cachedCert;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to load Elasticsearch CA certificate from {Path}. TLS validation will be skipped.", CaCertPath);
                return null;
            }
        }
    }
}
